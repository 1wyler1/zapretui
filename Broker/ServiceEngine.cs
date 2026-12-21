using System.Diagnostics;
using System.IO;
using System.Text;

namespace ZapretUI.Services;

internal sealed class ServiceEngine(string root, string lists) : RunnerPaths(root,lists), IDisposable
{
    private readonly object _sync = new();
    private Process? _process;
    private JobObject? _job;
    private RuntimeIntegrity? _verified;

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
    internal int? ExitCode { get { lock(_sync) return _exitCode; } }

    public string? LastError { get; private set; }

    public event Action<string>? LogReceived;
    public event Action<bool>? StateChanged;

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

        startInfo.Environment["EXEDIR"] = BinDir;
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
                    _verified?.Dispose();
                    _verified = null;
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
        RuntimeIntegrity? verified = null;
        try
        {
            verified = RuntimeIntegrity.Verify(CoreDir);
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
                _verified = verified;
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
                    _verified = null;
                }
            }
            if (started)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (Exception) { /* The job handle also terminates its child. */ }
            }
            verified?.Dispose();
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
        RuntimeIntegrity? files;

        lock (_sync)
        {
            procToStop = _process;
            jobToDispose = _job;
            files = _verified;
            _verified = null;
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
        files?.Dispose();
    }

    private void EmitLog(string line)
    {
        LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {line}");
    }

    public void Dispose() => Stop();
}
