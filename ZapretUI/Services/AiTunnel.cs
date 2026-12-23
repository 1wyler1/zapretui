using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ZapretUI.Services;

internal sealed class AiTunnel : IDisposable
{
    internal enum StartupStep { Recovery, Service, Core, Endpoint, Launch, Proxy, Desktop }
    internal StartupStep Step { get; set; } = StartupStep.Recovery;

    // Do not include arbitrary exception text: it can contain keys, endpoints or file paths.
    internal static string Failure(StartupStep step, Exception error, bool english)
    {
        if (error is OperationCanceledException) return UiText.Get("Запуск прерван.");
        string hint = error is AiServices.ConfigError ? error.Message : step switch
        {
            StartupStep.Recovery => english ? "Check access to the proxy backup in LocalAppData." : "Проверьте доступ к резервной копии прокси в LocalAppData.",
            StartupStep.Service => english ? "Check the ZapretUI.Network service." : "Проверьте, запущена ли служба ZapretUI.Network.",
            StartupStep.Core => english ? "Check access to core/ai/xray.exe and local ports." : "Проверьте доступ к core/ai/xray.exe и локальным портам.",
            StartupStep.Endpoint => english ? "Check the VPN server address and DNS." : "Проверьте адрес VPN-сервера и DNS.",
            StartupStep.Launch => english ? "Could not start Xray. Check Windows permissions." : "Не удалось запустить Xray. Проверьте права доступа в Windows.",
            StartupStep.Proxy => english ? "Windows could not apply the proxy script." : "Не удалось применить сценарий прокси Windows.",
            _ => english ? "Check desktop routing, hosts and DNS." : "Проверьте маршрут приложений, hosts и DNS."
        };
        var cause = error.GetBaseException();
        string code = cause is System.ComponentModel.Win32Exception win ? $" · Win32 {win.NativeErrorCode}"
            : cause is UnauthorizedAccessException ? " · Win32 5" : "";
        return $"[AI_{step.ToString().ToUpperInvariant()}{code}] {hint}";
    }

    private readonly JobObject _job = new();
    private Process? _process;
    private bool _desktop;
    private volatile bool _disposing;
    public bool Running => _process is { HasExited: false };
    public event Action? Exited;
    public int Port { get; private set; }
    private int _checkPort;
    public event Action<string>? RouteSeen;

    // Emit only fixed allowlist names. Discard the original access line, errors and probe traffic.
    internal static string? ObservedRoute(string? line, string[] domains)
    {
        if (line == null) return null;
        if (line.Contains(" accepted ", StringComparison.Ordinal) && line.Contains(" [app-", StringComparison.Ordinal))
        {
            var target = AiDesktop.For(domains).FirstOrDefault(t => line.EndsWith($" [{t.Tag} -> vpn]", StringComparison.Ordinal));
            return target == null ? null : "TCP · " + target.Name;
        }
        if (!line.EndsWith(" [local -> vpn]", StringComparison.Ordinal)) return null;
        const string start = " accepted //";
        int a = line.IndexOf(start, StringComparison.Ordinal);
        int b = line.LastIndexOf(":443 [local -> vpn]", StringComparison.Ordinal);
        if (a < 0 || b <= a + start.Length) return null;
        var host = line[(a + start.Length)..b].TrimEnd('.');
        return domains.FirstOrDefault(d => host.Equals(d, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));
    }

    internal static string Executable => Path.Combine(ZapretRunner.RuntimePath(AppContext.BaseDirectory),"ai","xray.exe");

    internal async Task StartCoreAsync(AiServices.Profile profile, string[] domains, CancellationToken ct, string[]? desktopDomains = null)
    {
        Step = StartupStep.Core;
        if (domains.Length == 0) throw new AiServices.ConfigError(UiText.Get("Выберите хотя бы один сервис."));
        if (!File.Exists(Executable)) throw new AiServices.ConfigError(UiText.Get("В сборке нет core/ai/xray.exe. Пересоберите проект."));
        SafeFiles.Check(Executable);
        using var exe = new FileStream(Executable,FileMode.Open,FileAccess.Read,FileShare.Read,65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (Convert.ToHexString(await SHA256.HashDataAsync(exe, ct)) !=
            "1CA7A2CF61BA2C5D20B21A80D405B57933939751081CB289F07BD8DDF7CC3185")
            throw new AiServices.ConfigError(UiText.Get("Контрольная сумма ядра не совпала. Запуск отменён."));
        // Reserve both listeners throughout DNS resolution.
        string config;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            using var check = new TcpListener(IPAddress.Loopback, 0);
            check.Start();
            _checkPort = ((IPEndPoint)check.LocalEndpoint).Port;
            config = AiServices.Config(profile,domains,Port,_checkPort,desktopDomains);
            Step = StartupStep.Endpoint;
            config = await NetworkPolicy.PinEndpoints(config,profile.Subscription,ct);
        }
        var info = new ProcessStartInfo(Executable,"run -c stdin:")
        {
            WorkingDirectory = Path.GetDirectoryName(Executable)!,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false), RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        ct.ThrowIfCancellationRequested();
        Step = StartupStep.Launch;
        var child = _process = Process.Start(info) ?? throw new IOException();
        if (!_job.AddProcess(child.Handle)) throw new AiServices.ConfigError(UiText.Get("Windows не разрешила привязать ядро к приложению."));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        child.OutputDataReceived += (_, e) =>
        {
            if (!_disposing && ObservedRoute(e.Data,desktopDomains ?? domains) is { } name && seen.Add(name))
                RouteSeen?.Invoke(name);
        };
        child.BeginOutputReadLine();
        // Drain stderr for the lifetime of the process, beyond the startup timeout.
        _ = DrainAsync(child.StandardError.BaseStream);
        await child.StandardInput.WriteAsync(config.AsMemory(),ct);
        child.StandardInput.Close();
        var expected = AiDesktop.For(desktopDomains ?? domains)
            .Select(t => new IPEndPoint(IPAddress.Parse(t.Address),443))
            .Append(new IPEndPoint(IPAddress.Loopback,Port))
            .Append(new IPEndPoint(IPAddress.Loopback,_checkPort)).ToArray();
        for (int i=0; i<60 && !child.HasExited; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (ListenerOwner.Owns(child.Id,expected) && !child.HasExited) return;
            await Task.Delay(75,ct);
        }
        throw new AiServices.ConfigError(UiText.Get("Ядро не запустилось. Проверьте параметры ключа и его транспорт."));
    }

    private static async Task DrainAsync(Stream stream)
    {
        try { await stream.CopyToAsync(Stream.Null, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    internal async Task StartAsync(AiServices.Profile profile, string[] domains, Action enableRoutes, CancellationToken ct, string[]? desktopDomains = null)
    {
        desktopDomains ??= domains;
        await StartCoreAsync(profile, domains, ct, desktopDomains);
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposing, this);
        Step = StartupStep.Proxy;
        enableRoutes();
        if (AiDesktop.Selected(desktopDomains))
        {
            Step = StartupStep.Desktop;
            try
            {
                _desktop = BrokerClient.ApplyDesktop(desktopDomains,_process!.Id);
                if (!_desktop) throw new AiServices.ConfigError(UiText.Get("Не удалось активировать маршрут приложения."));
                await AiDesktop.VerifyAsync(desktopDomains,ct);
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SocketException)
            {
                throw new AiServices.ConfigError(UiText.Get("Не удалось применить маршрут приложения. Проверьте доступ к файлу hosts и DNS Windows."),ex);
            }
        }
        _process!.Exited += (_,_) => { if (!_disposing) Exited?.Invoke(); };
        _process.EnableRaisingEvents = true;
        if (!Running) throw new IOException();
    }

    internal async Task<int> TestAsync(string domain, CancellationToken ct)
    {
        using var client = new HttpClient(new SocketsHttpHandler {
            UseProxy = true, Proxy = new WebProxy("http://127.0.0.1:" + _checkPort),
            AllowAutoRedirect = false, UseCookies = false, MaxResponseHeadersLength = 128 });
        using var r = await client.GetAsync(domain == "gemini.google.com" ? "https://gemini.google.com/app" : $"https://{domain}/",HttpCompletionOption.ResponseHeadersRead,ct);
        return (int)r.StatusCode;
    }

    public void Dispose()
    {
        if (_disposing) return;
        _disposing = true;
        try
        {
            if (_desktop) BrokerClient.ClearDesktop();
        }
        finally
        {
            try { if (Running) _process!.Kill(); }
            catch (Exception) { /* The job handle also terminates the child. */ }
            _job.Dispose();
            try { _process?.WaitForExit(2000); }
            catch (InvalidOperationException) { }
            finally { _process?.Dispose(); }
        }
    }
}
