using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZapretUI.Services;

// Only a local, read-only PAC endpoint. No keys or user data in the script.
internal sealed class AiRouting : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _path = "/zapretui-" + Guid.NewGuid().ToString("N") + ".pac";
    private readonly byte[] _response;
    internal string Url { get; }

    internal static string Script(string[] domains, int port, int videoPort = 0, string[]? exclusions = null, int pagePort = 0) =>
        "function FindProxyForURL(url,host){host=host.toLowerCase().replace(/\\.$/,'');" +
        "if(!/^(https|wss):/i.test(url))return 'DIRECT';" +
        "var d=" + JsonSerializer.Serialize(domains) +
        ";for(var i=0;i<d.length;i++){if(host===d[i]||dnsDomainIs(host,'.'+d[i]))return 'PROXY 127.0.0.1:" +
        port + "';}" +
        (videoPort == 0 ? "" :
            "if(/^https:/i.test(url)&&/" + VideoRelay.Pattern + "/.test(host)){" +
            "var x=" + JsonSerializer.Serialize(exclusions ?? []) + ";" +
            "for(var j=0;j<x.length;j++)if(host===x[j]||dnsDomainIs(host,'.'+x[j]))return 'DIRECT';" +
            "return 'PROXY 127.0.0.1:" + videoPort + "; DIRECT';}" +
            YouTubePage.PacRule(pagePort, exclusions)) +
        "return 'DIRECT';}";

    public AiRouting(string[] domains, int port, int videoPort = 0, string[]? exclusions = null, int pagePort = 0)
    {
        string script = Script(domains, port, videoPort, exclusions, pagePort);
        _response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/x-ns-proxy-autoconfig\r\n" +
            $"Cache-Control: no-store\r\nContent-Length: {script.Length}\r\nConnection: close\r\n\r\n{script}");
        _listener.ExclusiveAddressUse = true;
        try { _listener.Start(8); }
        catch { _listener.Dispose(); _stop.Dispose(); throw; }
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{_path}";
        _ = Serve(_stop.Token);
    }

    private readonly SemaphoreSlim _slots = new(32);
    private async Task LimitedReply(TcpClient client,CancellationToken ct)
    {
        try { await Reply(client,ct).ConfigureAwait(false); }
        finally { _slots.Release(); }
    }

    private async Task Serve(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (!_slots.Wait(0)) client.Dispose();
                else _ = LimitedReply(client, ct);
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (SocketException)
            {
                try { await Task.Delay(150, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task Reply(TcpClient client, CancellationToken ct)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(2500);
            try
            {
                var stream = client.GetStream();
                byte[] buf = new byte[8192];
                int n = 0;
                while (n < buf.Length)
                {
                    int read = await stream.ReadAsync(buf.AsMemory(n), timeout.Token);
                    if (read == 0) return;
                    n += read;
                    if (buf.AsSpan(0,n).IndexOf("\r\n\r\n"u8) < 0) continue;
                    if (Encoding.ASCII.GetString(buf,0,n).StartsWith($"GET {_path} HTTP/1.", StringComparison.Ordinal))
                        await stream.WriteAsync(_response, timeout.Token);
                    return;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
        }
    }

    private static readonly string StateFile = UserDataPaths.Route;
    private sealed record Backup(string Url, int Flags, string? Previous = null, string? InactiveUrl = null);
    private Backup? _backup;

    public void Enable(AiRouting? previous = null)
    {
        if (previous == null) Recover();
        var old = Read();
        if (previous == null
            ? (old.Flags & ~9) != 0
            : previous._backup == null || old.Url != previous.Url || old.Flags != 5)
            throw new AiServices.ConfigError(Conflict(old.Flags));
        using var lease = SafeFiles.Guard(StateFile);
        var backup = new Backup(Url, previous?._backup?.Flags ?? old.Flags, previous?.Url,
            previous == null ? old.Url : previous._backup!.InactiveUrl);
        string tmp = StateFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, backup);
                file.Flush(true);
            }
            File.Move(tmp, StateFile, overwrite: previous != null);
        }
        finally { File.Delete(tmp); }
        try { SwitchScript(old, Url, Read, Set); }
        catch
        {
            if (previous == null && Read().Url != Url) File.Delete(StateFile);
            throw;
        }
        _backup = backup;
        if (previous != null) previous._backup = null;
    }

    private static string Conflict(int flags) => (flags & 2) != 0
        ? UiText.Get("В Windows включён ручной прокси. Проверьте «Параметры → Сеть и Интернет → Прокси-сервер».")
        : (flags & 4) != 0
            ? UiText.Get("В Windows включён другой сценарий прокси. Проверьте «Сеть и Интернет → Прокси-сервер → Использовать сценарий настройки».")
            : UiText.Get("Настройки сети изменились. Отключите и снова подключите VPN.");

    private static bool OwnUrl(string? url, out int port)
    {
        port = 0;
        if (url == null) return false;
        var match = Regex.Match(url, @"\Ahttp://127\.0\.0\.1:([1-9][0-9]{0,4})/zapretui-[0-9a-f]{32}\.pac\z");
        return match.Success && int.TryParse(match.Groups[1].Value, out port) && port <= 65535;
    }

    private static bool Listening(int port) =>
        System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Any(ep => ep.Port == port && (ep.Address.Equals(IPAddress.Loopback) ||
                ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any)));

    // Called under the AI mutex, before starting either local proxy.
    public static bool Recover() => RecoverState(StateFile, Read, Set, Listening);

    internal static bool RecoverState(string path, Func<(int Flags,string Url)> read,
        Action<int,string> set, Func<int,bool> listening)
    {
        using var lease = SafeFiles.Guard(path);
        Backup? backup = null;
        bool exists = File.Exists(path);
        if (exists)
        {
            try { backup = JsonSerializer.Deserialize<Backup>(SafeFiles.Read(path,65536)); }
            catch (JsonException) { /* Interrupted or damaged backup. Never apply its contents. */ }
            if (backup != null && ((backup.Flags & ~9) != 0 || !OwnUrl(backup.Url, out _) ||
                (backup.Previous != null && !OwnUrl(backup.Previous, out _)))) backup = null;
        }
        var current = read();
        if (!OwnUrl(current.Url, out int port))
        {
            if (exists) File.Delete(path);
            return false;
        }
        if (listening(port))
            throw new AiServices.ConfigError(UiText.Get("Локальный прокси ZapretUI ещё работает. Закройте второй экземпляр программы и повторите подключение."));

        bool matched = backup != null && (current.Url == backup.Url || current.Url == backup.Previous);
        // With no backup, remove only our PAC bit. Keep manual proxy and auto-detect as found.
        int flags = matched && current.Flags == 5 ? backup!.Flags : WithoutPac(current.Flags);
        string url = matched && current.Flags == 5 ? SafeInactive(backup!.InactiveUrl) : "";
        if (read() != current) throw new AiServices.ConfigError(UiText.Get("Параметры прокси изменились. Повторите подключение."));
        set(flags, url);
        if (read().Url == current.Url) throw new IOException(UiText.Get("Windows не отключила старый сценарий ZapretUI."));
        if (exists) File.Delete(path);
        return true;
    }

    internal static string SafeInactive(string? url) =>
        url is {Length: >0 and <=2048} && !url.Any(char.IsControl) &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 &&
        (uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback)) ? url : "";

    private static int WithoutPac(int flags) => (flags & ~4) == 0 ? 1 : flags & ~4;

    // Saving the backup can take time. A different VPN may take over before
    // the write, or while WinINet is publishing the new script.
    internal static void SwitchScript((int Flags, string Url) previous, string url,
        Func<(int Flags, string Url)> read, Action<int, string> set)
    {
        var current = read();
        if (current != previous) throw new AiServices.ConfigError(Conflict(current.Flags));
        try
        {
            set(5, url);
            if (read() != (5, url)) throw new IOException("PAC");
        }
        catch
        {
            RestoreScript(previous, url, read, set);
            throw;
        }
    }

    internal static void RestoreScript((int Flags, string Url) previous, string url,
        Func<(int Flags, string Url)> read, Action<int, string> set)
    {
        var current = read();
        if (current.Url != url) return;
        if (read() != current)
            throw new AiServices.ConfigError(UiText.Get("Параметры прокси изменились. Повторите подключение."));
        // Keep any manual proxy / auto-detect flags changed outside ZapretUI.
        if (current.Flags == 5) set(previous.Flags, previous.Url);
        else set(WithoutPac(current.Flags), "");
        if (read().Url == url) throw new IOException("PAC");
    }

    private static void Restore(Backup backup)
    {
        using var lease = SafeFiles.Guard(StateFile);
        RestoreScript((backup.Flags, SafeInactive(backup.InactiveUrl)), backup.Url, Read, Set);
        File.Delete(StateFile);
    }

    // An interactive removal can fail. The old listener must remain usable
    // until Windows has stopped referring to its PAC.
    internal void Disable()
    {
        if (_backup == null) return;
        Restore(_backup);
        _backup = null;
    }

    public void Dispose()
    {
        try { Disable(); }
        finally { _stop.Cancel(); _listener.Dispose(); _stop.Dispose(); }
    }

    // WinINet INTERNET_PER_CONN_OPTION_LISTW on Windows x64.
    [StructLayout(LayoutKind.Sequential)]
    private struct Option { public int Kind; public nint Value; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Options { public int Size; public nint Name; public int Count, Error; public nint Items; }
    [DllImport("wininet.dll", EntryPoint="InternetQueryOptionW", SetLastError=true)]
    private static extern bool Query(nint h, int opt, ref Options list, ref int size);
    [DllImport("wininet.dll", EntryPoint="InternetSetOptionW", SetLastError=true)]
    private static extern bool Apply(nint h, int opt, ref Options list, int size);
    [DllImport("wininet.dll", EntryPoint="InternetSetOptionW")]
    private static extern bool Notify(nint h, int opt, nint data, int size);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint p);

    private static Options List(nint ptr) => new() { Size = Marshal.SizeOf<Options>(), Count = 2, Items = ptr };

    internal static (int Flags, string Url) Read()
    {
        if (!Environment.Is64BitProcess) throw new PlatformNotSupportedException();
        var items = new Option[] { new() { Kind=10 }, new() { Kind=4 } };
        var pin = GCHandle.Alloc(items, GCHandleType.Pinned);
        try
        {
            var list = List(pin.AddrOfPinnedObject());
            int size = list.Size;
            if (!Query(0,75,ref list,ref size)) throw new IOException("WinINet query", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            return ((int)items[0].Value, Marshal.PtrToStringUni(items[1].Value) ?? "");
        }
        finally { if (items[1].Value != 0) GlobalFree(items[1].Value); pin.Free(); }
    }

    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", CharSet=CharSet.Unicode)]
    private static extern nint Broadcast(nint handle, uint message, nint wParam, string section,
        uint flags, uint timeout, out nint result);

    // A broadcast can wait on each hung window. Keep WinINet updates synchronous,
    // but coalesce their notifications and never wait on other apps on the UI thread.
    private static readonly object NotificationGate = new();
    private static bool _notifying, _notifyAgain;
    private static void NotifyWindows()
    {
        lock (NotificationGate)
        {
            if (_notifying) { _notifyAgain = true; return; }
            _notifying = true;
        }
        _ = Task.Run(() =>
        {
            while (true)
            {
                Broadcast(0xffff, 0x001A, 0, @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", 2, 100, out _);
                lock (NotificationGate)
                {
                    if (!_notifyAgain) { _notifying = false; return; }
                    _notifyAgain = false;
                }
            }
        });
    }

    private static void Set(int flags, string url)
    {
        var items = new Option[] { new() { Kind=1, Value=flags }, new() { Kind=4, Value=Marshal.StringToHGlobalUni(url) } };
        var pin = GCHandle.Alloc(items, GCHandleType.Pinned);
        try
        {
            var list = List(pin.AddrOfPinnedObject());
            if (!Apply(0,75,ref list,list.Size)) throw new IOException("WinINet apply", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            Notify(0,39,0,0);
            Notify(0,37,0,0);
            NotifyWindows();
        }
        finally { pin.Free(); Marshal.FreeHGlobal(items[1].Value); }
    }
}
