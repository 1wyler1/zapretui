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
    internal enum StartupStep { Recovery, Service, Core, Endpoint, Launch, Proxy, Desktop, Adapter, Applications }
    internal StartupStep Step { get; set; } = StartupStep.Recovery;
    internal bool AdapterLost { get; private set; }

    internal static AiServices.ConfigError AdapterFailure(string code, bool english) => new(code switch
    {
        VpnTunnel.AppLaunch => english
            ? "Could not start app routing. Check the ZapretUI service and WinDivert. Full VPN was not enabled."
            : "Не удалось запустить VPN для программ. Проверьте службу ZapretUI и WinDivert. Полный VPN не включался.",
        VpnTunnel.Busy => english ? "The previous VPN adapter is still in use. Wait a few seconds and reconnect."
            : "Прежний VPN-адаптер ещё занят. Подождите несколько секунд и повторите подключение.",
        VpnTunnel.Routes => english ? "Windows did not activate both VPN routes in time. Check for another full VPN."
            : "Windows не успела включить маршруты VPN. Проверьте, не работает ли другой полный VPN.",
        VpnTunnel.Stopped => english ? "The local VPN router stopped during startup. Check Wintun and the service."
            : "Локальный маршрутизатор остановился при запуске. Проверьте Wintun и службу ZapretUI.",
        VpnTunnel.Integrity => english ? "VPN component verification failed. Reinstall ZapretUI."
            : "Компоненты VPN не прошли проверку. Переустановите ZapretUI.",
        VpnTunnel.Bridge => english ? "The service could not verify the local VPN connection. Reconnect."
            : "Служба не смогла подтвердить локальное соединение VPN. Подключитесь снова.",
        _ => english ? "The Windows service could not start the local VPN adapter. Check Wintun and ZapretUI.Network."
            : "Служба не смогла запустить локальный VPN-адаптер. Проверьте Wintun и ZapretUI.Network."
    });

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
            StartupStep.Adapter => english ? "Could not enable the VPN adapter. Check the service, Wintun and other active VPNs." : "Не удалось запустить VPN-адаптер. Проверьте службу, Wintun и другие подключённые VPN.",
            StartupStep.Applications => english ? "Could not start app routing. Check the ZapretUI service and WinDivert." : "Не удалось подключить программы. Проверьте службу ZapretUI и WinDivert.",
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
    internal int DiagnosticPort => _checkPort;
    internal int? PhysicalIndex { get; private set; }
    internal string? PhysicalName { get; private set; }
    private TunnelRequest? _bridge;
    private bool _routerStarted;
    private readonly CancellationTokenSource _lifetime = new();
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

    internal async Task StartCoreAsync(AiServices.Profile profile, string[] domains, CancellationToken ct, string[]? desktopDomains = null, bool full=false, string[]? applications=null, string? probeAdapter=null)
    {
        bool needsRouter=full || applications is { Length: >0 };
        if (needsRouter && probeAdapter != null) throw new InvalidDataException();
        Step = StartupStep.Core;
        if (domains.Length == 0 && !needsRouter) throw new AiServices.ConfigError(UiText.Get("Выберите хотя бы один сервис."));
        if (!File.Exists(Executable)) throw new AiServices.ConfigError(UiText.Get("В сборке нет core/ai/xray.exe. Пересоберите проект."));
        SafeFiles.Check(Executable);
        using var exe = new FileStream(Executable,FileMode.Open,FileAccess.Read,FileShare.Read,65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (Convert.ToHexString(await SHA256.HashDataAsync(exe, ct)) !=
            "1CA7A2CF61BA2C5D20B21A80D405B57933939751081CB289F07BD8DDF7CC3185")
            throw new AiServices.ConfigError(UiText.Get("Контрольная сумма ядра не совпала. Запуск отменён."));
        // During handover Windows may still route endpoint DNS into the old tunnel.
        if (full)
        {
            Step = StartupStep.Adapter;
            var physical = await Task.Run(() => VpnTunnel.WaitForPhysicalAsync(ct), ct)
                ?? throw new AiServices.ConfigError(UiText.English
                    ? "An active Ethernet or Wi-Fi connection is required. Disconnect any other full VPN."
                    : "Нужен активный Ethernet или Wi-Fi. Отключите другой полный VPN.");
            PhysicalIndex = physical.GetIPProperties().GetIPv4Properties().Index;
            PhysicalName = physical.Name;
        }
        // Reserve both listeners throughout DNS resolution.
        string config;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            using var check = new TcpListener(IPAddress.Loopback, 0);
            check.Start();
            _checkPort = ((IPEndPoint)check.LocalEndpoint).Port;
            using var bridge = needsRouter ? new TcpListener(IPAddress.Loopback,0) : null;
            bridge?.Start();
            config = AiServices.Config(profile,domains,Port,_checkPort,desktopDomains);
            Step = StartupStep.Endpoint;
            config = await NetworkPolicy.PinEndpoints(config,profile.Subscription,ct);
            if (probeAdapter != null) config=VpnTunnel.PinTransport(config,probeAdapter);
            if(bridge!=null)
            {
                Step=full ? StartupStep.Adapter : StartupStep.Applications;
                _bridge = new(full,full ? [] : applications!,((IPEndPoint)bridge.LocalEndpoint).Port,Guid.NewGuid());
                config=VpnTunnel.WithBridge(config,_bridge,PhysicalName);
            }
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
        if(_bridge!=null) expected=[..expected,new IPEndPoint(IPAddress.Loopback,_bridge.Port)];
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

    internal async Task StartAsync(AiServices.Profile profile, string[] domains, Action enableRoutes, CancellationToken ct, string[]? desktopDomains = null, bool full=false, string[]? applications=null)
    {
        desktopDomains ??= domains;
        await StartCoreAsync(profile, domains, ct, desktopDomains,full,applications);
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposing, this);
        if (full)
        {
            Step = StartupStep.Endpoint;
            using var probe = VpnSpeedProbe.Client(DiagnosticPort);
            await VpnSpeedProbe.VerifyBeforeRoutingAsync(probe, ct);
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposing, this);
        }
        Step = StartupStep.Proxy;
        enableRoutes();
        if (AiDesktop.Selected(desktopDomains))
        {
            Step = StartupStep.Desktop;
            try
            {
                int pid = _process!.Id;
                _desktop = true;
                if (!await Task.Run(() => BrokerClient.ApplyDesktop(desktopDomains,pid), ct))
                    throw new AiServices.ConfigError(UiText.Get("Не удалось активировать маршрут приложения."));
                ct.ThrowIfCancellationRequested();
                await AiDesktop.VerifyAsync(desktopDomains,ct);
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SocketException)
            {
                throw new AiServices.ConfigError(UiText.Get("Не удалось применить маршрут приложения. Проверьте доступ к файлу hosts и DNS Windows."),ex);
            }
        }
        if(_bridge is { } adapter)
        {
            ct.ThrowIfCancellationRequested();
            Step=adapter.Full ? StartupStep.Adapter : StartupStep.Applications;
            _routerStarted=true;
            var request=new BrokerRequest(adapter.Full ? Operation.TunnelStart : Operation.AppRouterStart,
                Xray:_process!.Id,Tunnel:adapter);
            // Keep the shared pipe in sync by consuming the reply. On cancellation
            // only terminate this startup's private client; the service watches it
            // and can abandon a pending router start without waiting for its timeout.
            using var abortStartup=ct.Register(() => { _ = Task.Run(_job.Dispose); });
            var outcome=await Task.Run(()=>BrokerClient.Call(request),ct);
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposing,this);
            if(outcome.Error!=null)
                throw AdapterFailure(!adapter.Full && outcome.Error is not (VpnTunnel.Integrity or VpnTunnel.Bridge)
                    ? VpnTunnel.AppLaunch : outcome.Error,UiText.English);
            _=MonitorAdapterAsync(_lifetime.Token);
        }
        _process!.Exited += (_,_) => { if (!_disposing) Exited?.Invoke(); };
        _process.EnableRaisingEvents = true;
        if (!Running) throw new IOException();
    }

    internal bool UsesAdapter => _routerStarted && _bridge?.Full == true;
    internal bool UsesAppRouter => _routerStarted && _bridge?.Full == false;
    internal static Task<bool> AdapterReadyAsync(CancellationToken ct) =>
        PollAdapterAsync(() => BrokerClient.Call(new(Operation.TunnelStatus)).Error, ct);

    // A single route snapshot can be incomplete during a Windows network change.
    // Retry only this case. A dead router must be reported immediately.
    internal static async Task<bool> PollAdapterAsync(Func<string?> status, CancellationToken ct)
    {
        for (int i = 0; ; i++)
        {
            var error = await Task.Run(status,ct).WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (error != VpnTunnel.Routes || i == 2) return error == null;
            await Task.Delay(300,ct).ConfigureAwait(false);
        }
    }

    private async Task MonitorAdapterAsync(CancellationToken ct)
    {
        try
        {
            while(!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3),ct).ConfigureAwait(false);
                if(!await AdapterReadyAsync(ct).ConfigureAwait(false)) break;
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){return;}
        catch(IOException) {}
        if(!ct.IsCancellationRequested && !_disposing)
        {
            AdapterLost = true;
            Exited?.Invoke();
        }
    }

    internal async Task<int> TestAsync(string domain, CancellationToken ct)
    {
        using var client = new HttpClient(new SocketsHttpHandler {
            UseProxy = true, Proxy = new WebProxy("http://127.0.0.1:" + _checkPort),
            AllowAutoRedirect = false, UseCookies = false, MaxResponseHeadersLength = 128 });
        using var r = await client.GetAsync(domain == "speed.cloudflare.com" ? "https://speed.cloudflare.com/__down?bytes=1024" : domain == "gemini.google.com" ? "https://gemini.google.com/app" : $"https://{domain}/",HttpCompletionOption.ResponseHeadersRead,ct);
        return (int)r.StatusCode;
    }

    public void Dispose()
    {
        if (_disposing) return;
        _disposing = true;
        try
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            try
            {
                if(_routerStarted && BrokerClient.Call(new(Operation.TunnelStop)).Error is { } code)
                    throw AdapterFailure(code,UiText.English);
            }
            finally { if (_desktop) BrokerClient.ClearDesktop(); }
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
