using System.Diagnostics;
using System.IO;
using System.Text;

namespace ZapretUI.Services;

public sealed class ZapretRunner : IDisposable
{
    private readonly object _sync = new();
    private Process? _process;
    private JobObject? _job;

    public string CoreDir { get; }
    public string BinDir { get; }
    public string ListsDir { get; }
    public string LuaDir { get; }
    public string WinwsExePath { get; }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public int? CurrentPid
    {
        get
        {
            lock (_sync)
            {
                return _process is { HasExited: false } p ? p.Id : null;
            }
        }
    }

    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Older builds may not emit the Lua startup line. Retain the former startup delay as a fallback.
    internal async Task WaitForReadyAsync(CancellationToken ct)
    {
        try { await _ready.Task.WaitAsync(TimeSpan.FromMilliseconds(700), ct).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    internal const int DllInitializationFailed = unchecked((int)0xC0000142);
    private int? _exitCode;

    internal async Task<bool> StartForTestAsync(string[] args, bool game, bool telegram, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (Start(args, game, telegram))
                await WaitForReadyAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_process is { HasExited: false }) return true;
                if (_process is { HasExited: true } exited) _exitCode = exited.ExitCode;
                if (attempt != 0 || _exitCode != DllInitializationFailed) return false;
            }
            EmitLog(UiText.Get("[ТЕСТ] Windows не удалось загрузить библиотеку движка (0xC0000142). Повторяю запуск один раз."));
            await Task.Delay(650, ct).ConfigureAwait(false);
        }
    }

    public string? LastError { get; private set; }

    public event Action<string>? LogReceived;
    public event Action<bool>? StateChanged;

    public ZapretRunner()
    {
        CoreDir = Path.Combine(AppContext.BaseDirectory, "core");
        BinDir = Path.Combine(CoreDir, "bin");
        ListsDir = Path.Combine(CoreDir, "lists");
        LuaDir = Path.Combine(CoreDir, "lua");
        WinwsExePath = Path.Combine(BinDir, "winws2.exe");
    }

    public bool Start(string[] argsTemplate, bool gameFilterEnabled, bool telegramEnabled = true)
    {
        Stop();
        lock (_sync) _exitCode = null;
        LastError = null;

        if (!File.Exists(WinwsExePath))
        {
            EmitLog(UiText.Format($"[ОШИБКА] Не найден файл движка: {WinwsExePath}"));
            return false;
        }

        if (!Directory.Exists(LuaDir))
        {
            EmitLog(UiText.Format($"[ОШИБКА] Не найдена папка с Lua-скриптами: {LuaDir}"));
            return false;
        }

        if (!Directory.Exists(ListsDir))
        {
            EmitLog(UiText.Format($"[ОШИБКА] Не найдена папка со списками: {ListsDir}"));
            return false;
        }

        try
        {
            EnsureUserLists();
            EnsureTelegramIpset();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastError = UiText.Format($"Не удалось подготовить списки: {ex.Message}");
            EmitLog(UiText.Format($"[ОШИБКА] {LastError}"));
            return false;
        }

        string rawArgs = string.Join(" ", argsTemplate);
        string resolvedArgs = ResolvePlaceholders(rawArgs, gameFilterEnabled, telegramEnabled);

        EmitLog(UiText.Format($"[СТАРТ] Запуск winws2.exe (GameFilter: {(gameFilterEnabled ? UiText.Get("ВКЛ") : UiText.Get("ВЫКЛ"))}, Telegram: {(telegramEnabled ? UiText.Get("ВКЛ") : UiText.Get("ВЫКЛ"))})..."));

        var startInfo = new ProcessStartInfo
        {
            FileName = WinwsExePath,
            Arguments = resolvedArgs,
            WorkingDirectory = BinDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var process = new Process
        {
            StartInfo = startInfo
        };

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ready = ready;
        process.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            if (e.Data.StartsWith("JIT:", StringComparison.Ordinal)) ready.TrySetResult();
            EmitLog(e.Data);
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (_sync)
                {
                    if (_process != process) return;
                    LastError = e.Data;
                }
                EmitLog($"[ERR] {e.Data}");
            }
        };

        process.Exited += (_, _) =>
        {
            bool shouldNotify = false;
            int exitCode = 0;

            lock (_sync)
            {
                if (_process == process)
                {
                    try { exitCode = process.ExitCode; } catch { }
                    _exitCode = exitCode;
                    LastError ??= exitCode == DllInitializationFailed
                        ? UiText.Get("Сбой инициализации библиотеки движка (0xC0000142).")
                        : UiText.Format($"Движок завершился с кодом {exitCode}.");
                    _process = null;
                    ready.TrySetResult();
                    _job?.Dispose();
                    _job = null;
                    shouldNotify = true;
                }
            }

            if (shouldNotify)
            {
                process.Dispose();
                EmitLog(UiText.Format($"[СТОП] Процесс winws2.exe завершился (код: {exitCode})."));
                StateChanged?.Invoke(false);
            }
        };

        JobObject? job = null;
        bool started = false;
        try
        {
            job = new JobObject();
            started = process.Start();
            if (!started) throw new InvalidOperationException(UiText.Get("Не удалось запустить winws2.exe."));
            if (!job.AddProcess(process.Handle))
                throw new InvalidOperationException(UiText.Get("Не удалось привязать движок к ZapretUI."));

            // Publish ownership before enabling exit callbacks, even for a very short-lived child.
            lock (_sync)
            {
                _process = process;
                _job = job;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                int pid = process.Id;
                process.EnableRaisingEvents = true;
                if (_process != process || process.HasExited) return false;
                EmitLog(UiText.Format($"[ОК] Движок запущен (PID {pid})."));
                StateChanged?.Invoke(true);
            }
            return true;
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (_process == process)
                {
                    _process = null;
                    _job = null;
                }
            }
            if (started)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (Exception) { /* The job handle also terminates its child. */ }
            }
            job?.Dispose();
            process.Dispose();
            LastError = ex.Message;
            EmitLog(UiText.Format($"[ОШИБКА] {ex.Message}"));
            return false;
        }
    }

    public void Stop()
    {
        Process? procToStop;
        JobObject? jobToDispose;

        lock (_sync)
        {
            procToStop = _process;
            jobToDispose = _job;
            _process = null;
            _job = null;
        }

        if (procToStop != null)
        {
            try
            {
                if (!procToStop.HasExited)
                {
                    procToStop.Kill();
                    procToStop.WaitForExit(2000);
                }
            }
            catch (Exception ex)
            {
                EmitLog(UiText.Format($"[ПРЕДУПРЕЖДЕНИЕ] Не удалось мягко остановить процесс: {ex.Message}"));
            }
            finally
            {
                procToStop.Dispose();
            }

            EmitLog(UiText.Get("[СТОП] Обход остановлен."));
            StateChanged?.Invoke(false);
        }

        jobToDispose?.Dispose();
    }

    private void EnsureUserLists()
    {
        string[] userFiles =
        [
            "list-general-user.txt",
            "list-exclude-user.txt",
            "ipset-exclude-user.txt"
        ];

        foreach (string fileName in userFiles)
        {
            string path = Path.Combine(ListsDir, fileName);
            if (!File.Exists(path))
            {
                File.WriteAllText(path, string.Empty);
                EmitLog(UiText.Format($"[ИНФО] Создан пустой пользовательский список: {fileName}"));
            }
        }
    }

    private void EnsureTelegramIpset()
    {
        string path = Path.Combine(ListsDir, "ipset-telegram.txt");
        if (File.Exists(path))
        {
            // Старые сборки записывали UTF-8 BOM перед первой подсетью.
            using (var stream = File.OpenRead(path))
            {
                Span<byte> prefix = stackalloc byte[3];
                if (stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream:false) != prefix.Length ||
                    !prefix.SequenceEqual(Encoding.UTF8.Preamble)) return;
            }
            var bytes = File.ReadAllBytes(path);
            if (!bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)) return;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, bytes[Encoding.UTF8.Preamble.Length..]);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
            EmitLog(UiText.Get("[ИНФО] Удалена метка UTF-8 BOM из ipset-telegram.txt."));
            return;
        }

        string[] telegramCidrs =
        [
            "91.108.4.0/22",
            "91.108.8.0/22",
            "91.108.12.0/22",
            "91.108.16.0/22",
            "91.108.20.0/22",
            "91.108.56.0/22",
            "91.105.192.0/23",
            "95.161.64.0/20",
            "149.154.160.0/20",
            "185.76.151.0/24"
        ];

        File.WriteAllLines(path, telegramCidrs, new UTF8Encoding(false));
        EmitLog(UiText.Get("[ИНФО] Создан список IP дата-центров Telegram: ipset-telegram.txt"));
    }

    internal string ResolvePlaceholders(string template, bool gameFilterEnabled, bool telegramEnabled)
    {
        // Disabled options must not capture any substitute ports. Drop their entire profiles.
        if (!gameFilterEnabled || !telegramEnabled)
        {
            const string separator = " --new ";
            template = string.Join(separator, template.Split(separator).Where(profile =>
                (gameFilterEnabled || (!profile.Contains("--filter-tcp={GAME_TCP}") &&
                                       !profile.Contains("--filter-udp={GAME_UDP}"))) &&
                (telegramEnabled || !profile.Contains("--filter-udp={TG_UDP}"))));
        }

        return template
            .Replace(",{GAME_TCP}", gameFilterEnabled ? ",1024-65535" : "")
            .Replace(",{GAME_UDP}", gameFilterEnabled ? ",1024-65535" : "")
            .Replace(",{TG_UDP}", telegramEnabled ? ",596-599,1400,3478" : "")
            .Replace("{GAME_TCP}", "1024-65535")
            .Replace("{GAME_UDP}", "1024-65535")
            .Replace("{TG_UDP}", "596-599,1400,3478")
            .Replace("{BIN}", BinDir)
            .Replace("{LISTS}", ListsDir)
            .Replace("{LUA}", LuaDir)
            .Replace("{CORE}", CoreDir);
    }

    private void EmitLog(string line)
    {
        LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {line}");
    }

    public void Dispose() => Stop();
}
