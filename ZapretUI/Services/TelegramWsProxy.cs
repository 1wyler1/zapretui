using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace ZapretUI.Services;

public sealed class TelegramWsProxy : IDisposable
{
    // INCY uses 10808 for its local proxy. Keep the Telegram endpoint stable across restarts.
    public const int DefaultPort = 10828;
    internal const string GatewayAddress = StrategyStore.TelegramGateway;
    private static readonly IPAddress MainGatewayIp = IPAddress.Parse(GatewayAddress);

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly Dictionary<(IPAddress, string), HttpMessageInvoker> _invokers = new();
    private readonly ConcurrentDictionary<int, (IPAddress Ip, string Sni)> _winningRoutes = new();
    private readonly ConcurrentDictionary<int, bool> _loggedDcOk = new();
    private readonly ConcurrentDictionary<int, bool> _loggedDcErr = new();
    private readonly object _sync = new();

    private readonly object _timeoutLock = new();
    private long _directTimeouts;
    private int _activeRelays;
    private long? _firstFailure;
    private long _lastFailure;
    private bool _outageReported;
    private DateTime _lastTimeoutAt;

    internal void ClearTimeouts()
    {
        lock (_timeoutLock)
        {
            _directTimeouts = 0;
            _firstFailure = null;
            _outageReported = false;
        }
    }

    internal (long Count, DateTime Last) TimeoutSnapshot()
    {
        lock (_timeoutLock) return (_directTimeouts, _lastTimeoutAt);
    }

    internal void RelayOpened(CancellationToken ct)
    {
        lock (_timeoutLock)
        {
            ct.ThrowIfCancellationRequested();
            _activeRelays++;
            _firstFailure = null;
            _outageReported = false;
        }
    }

    internal void RelayClosed(CancellationToken ct)
    {
        // A stopped bridge cancels its token before starting a new generation.
        lock (_timeoutLock)
            if (!ct.IsCancellationRequested) _activeRelays--;
    }

    internal void RecordDirectTimeout(CancellationToken ct, TimeProvider clock)
    {
        lock (_timeoutLock)
        {
            if (ct.IsCancellationRequested) return;
            _lastTimeoutAt = clock.GetLocalNow().DateTime;
            _directTimeouts++;
            if (_activeRelays != 0 || _outageReported) return;

            // A gap between attempts starts a new observation window.
            long tick = clock.GetTimestamp();
            if (_firstFailure == null || clock.GetElapsedTime(_lastFailure, tick) > TimeSpan.FromSeconds(15))
                _firstFailure = tick;
            _lastFailure = tick;
            if (clock.GetElapsedTime(_firstFailure.Value, tick) < TimeSpan.FromSeconds(30)) return;
            _outageReported = true;
        }
        if (!ct.IsCancellationRequested) EmitLog(UiText.Get("[TG-WS] У моста нет активных соединений. Попытки подключения к Telegram завершаются по тайм-ауту уже 30 секунд или дольше."));
    }

    private int _directNotice;
    internal bool FirstDirectNotice() => Interlocked.Exchange(ref _directNotice, 1) == 0;

    public bool IsRunning { get; private set; }
    public event Action<string>? LogReceived;

    public void Start()
    {
        lock (_sync)
        {
            if (IsRunning) return;
            lock (_timeoutLock) _activeRelays = 0;
            ClearTimeouts();
            Interlocked.Exchange(ref _directNotice, 0);
            _loggedDcOk.Clear();
            _loggedDcErr.Clear();
            _winningRoutes.Clear();
            _cts = new CancellationTokenSource();

            try
            {
                _listener = new TcpListener(IPAddress.Loopback, DefaultPort);
                _listener.ExclusiveAddressUse = true;
                _listener.Start();
                IsRunning = true;
                EmitLog(UiText.Format($"[TG-WS] Мост запущен на 127.0.0.1:{DefaultPort} (автоподбор маршрута)."));
                _ = AcceptLoopAsync(_listener, _cts.Token);
            }
            catch (Exception ex)
            {
                EmitLog(UiText.Format($"[TG-WS] Не удалось занять порт {DefaultPort}: {ex.Message}"));
                StopInternal();
            }
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (!IsRunning && _listener == null) return;
            StopInternal();
            EmitLog(UiText.Get("[TG-WS] Мост Telegram остановлен."));
        }
    }

    private void StopInternal()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }

        foreach (var inv in _invokers.Values)
        {
            try { inv.Dispose(); } catch { }
        }
        _invokers.Clear();
        _winningRoutes.Clear();

        _listener = null;
        _cts = null;
    }

    private HttpMessageInvoker GetInvoker(IPAddress targetIp, string sni, CancellationToken ct)
    {
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            var key = (targetIp, sni);
            if (_invokers.TryGetValue(key, out var existing)) return existing;
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(4),
                ConnectCallback = async (_, token) =>
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await socket.ConnectAsync(targetIp, 443, token);
                        var netStream = new NetworkStream(socket, ownsSocket: true);
                        var ssl = new SslStream(netStream, leaveInnerStreamOpen: false);
                        try
                        {
                            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                            {
                                TargetHost = sni,
                                ApplicationProtocols = [SslApplicationProtocol.Http11]
                            }, token);
                            return ssl;
                        }
                        catch
                        {
                            ssl.Dispose();
                            throw;
                        }
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            };
            return _invokers[key] = new HttpMessageInvoker(handler);
        }
    }

    private readonly SemaphoreSlim _slots = new(128);
    // Telegram publishes these networks at https://core.telegram.org/resources/cidr.txt
    private static readonly System.Net.IPNetwork[] Networks = new[] {
        "91.108.56.0/22","91.108.4.0/22","91.108.8.0/22","91.108.16.0/22","91.108.12.0/22",
        "149.154.160.0/20","91.105.192.0/23","91.108.20.0/22","185.76.151.0/24",
        "2001:b28:f23d::/48","2001:b28:f23f::/48","2001:67c:4e8::/48","2001:b28:f23c::/48","2a0a:f280::/32"
    }.Select(System.Net.IPNetwork.Parse).ToArray();

    internal static bool Allowed(IPAddress ip, int port)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return port is 80 or 443 or 5222 && Networks.Any(n => n.Contains(ip));
    }

    private async Task ServeClient(TcpClient client, CancellationToken token)
    {
        try { await HandleClientAsync(client, token).ConfigureAwait(false); }
        finally { _slots.Release(); }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (!_slots.Wait(0)) client.Dispose();
                else _ = ServeClient(client, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                try { await Task.Delay(150, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();
                string dstHost;
                int dstPort;
                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    handshake.CancelAfter(TimeSpan.FromSeconds(10));
                    var hello = handshake.Token;
                    // 1. SOCKS5 приветствие
                    var head = new byte[2];
                    if (!await ReadExactAsync(stream, head, 2, hello) || head[0] != 0x05)
                        return;

                    var methods = new byte[head[1]];
                    if (!await ReadExactAsync(stream, methods, methods.Length, hello))
                        return;

                    if (!methods.Contains((byte)0))
                    {
                        await stream.WriteAsync(new byte[] { 0x05, 0xFF }, hello);
                        return;
                    }
                    await stream.WriteAsync(new byte[] { 0x05, 0x00 }, hello);

                    // 2. SOCKS5 CONNECT
                    var req = new byte[4];
                    if (!await ReadExactAsync(stream, req, 4, hello) || req[0] != 0x05)
                        return;

                    if (req[1] != 0x01)
                    {
                        await stream.WriteAsync(new byte[] { 0x05, 0x07, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, hello);
                        return;
                    }

                    switch (req[3])
                    {
                        case 0x01:
                            var ip4 = new byte[4];
                            if (!await ReadExactAsync(stream, ip4, 4, hello)) return;
                            dstHost = new IPAddress(ip4).ToString();
                            break;
                        case 0x03:
                            var lenBuf = new byte[1];
                            if (!await ReadExactAsync(stream, lenBuf, 1, hello)) return;
                            var dom = new byte[lenBuf[0]];
                            if (!await ReadExactAsync(stream, dom, dom.Length, hello)) return;
                            dstHost = Encoding.ASCII.GetString(dom);
                            break;
                        case 0x04:
                            var ip6 = new byte[16];
                            if (!await ReadExactAsync(stream, ip6, 16, hello)) return;
                            dstHost = new IPAddress(ip6).ToString();
                            break;
                        default:
                            return;
                    }

                    var portBuf = new byte[2];
                    if (!await ReadExactAsync(stream, portBuf, 2, hello)) return;
                    dstPort = BinaryPrimitives.ReadUInt16BigEndian(portBuf);
                    // Pin the approved IP before acknowledging CONNECT. Never resolve an arbitrary SOCKS name.
                    IPAddress? target = null;
                    if (IPAddress.TryParse(dstHost, out var literal)) target = literal;
                    else if (dstHost.EndsWith(".telegram.org", StringComparison.OrdinalIgnoreCase)
                        && Uri.CheckHostName(dstHost) == UriHostNameType.Dns)
                        target = (await Dns.GetHostAddressesAsync(dstHost, hello)).FirstOrDefault(ip => Allowed(ip,dstPort));
                    if (target == null || !Allowed(target,dstPort))
                    {
                        await stream.WriteAsync(new byte[] {5,2,0,1,0,0,0,0,0,0},hello);
                        return;
                    }
                    dstHost = target.ToString();

                    await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, hello);

                }
                // 3. Читаем стартовые 64 байта MTProto obfuscated2
                var init = new byte[64];
                int readInit = await ReadInitialChunkAsync(stream, init, ct);
                if (readInit <= 0) return;

                int dc = 0;
                bool known = readInit == 64 && TryExtractDc(init, dstHost, out dc);
                if (known)
                {
                    using var ws = await ConnectTelegramWsAsync(dc, ct);
                    if (ws != null)
                    {
                        await ws.SendAsync(init.AsMemory(), WebSocketMessageType.Binary, endOfMessage: true, ct);
                        RelayOpened(ct);
                        try { await BridgeTcpAndWsAsync(stream, ws, ct); }
                        finally { RelayClosed(ct); }
                        return;
                    }
                }
                try { await RelayDirectTcpAsync(stream, dstHost, dstPort, init.AsMemory(0, readInit), !known, ct); }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                {
                    RecordDirectTimeout(ct, TimeProvider.System);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    RecordDirectTimeout(ct, TimeProvider.System);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                string msg = ex.InnerException?.Message ?? ex.Message;
                EmitLog(UiText.Format($"[TG-WS] Разрыв сессии: {msg}"));
            }
        }
    }

    public void ResetRouteCache()
    {
        _winningRoutes.Clear();
        _loggedDcOk.Clear();
        _loggedDcErr.Clear();
    }

    internal static (IPAddress Ip, string Sni)[] Routes(int dc, IPAddress[] ips,
        (IPAddress Ip, string Sni)? cached)
    {
        string host = $"kws{dc}.web.telegram.org";
        var routes = new List<(IPAddress Ip, string Sni)>();
        if (cached is { } first) routes.Add(first);
        // DC2 и DC4 работали через шлюз напрямую. DNS остаётся запасным маршрутом.
        if (dc is 2 or 4)
        {
            routes.Add((MainGatewayIp, "web.telegram.org"));
            routes.Add((MainGatewayIp, host));
        }
        foreach (var ip in ips.Distinct().Take(2))
        {
            routes.Add((ip, host));
            routes.Add((ip, "web.telegram.org"));
        }
        if (dc != 3 && ips.Length == 0)
        {
            routes.Add((MainGatewayIp, host));
            routes.Add((MainGatewayIp, "web.telegram.org"));
        }
        return routes.Distinct().ToArray();
    }

    private async Task<ClientWebSocket?> ConnectTelegramWsAsync(int dc, CancellationToken ct)
    {
        string wsHost = $"kws{dc}.web.telegram.org";

        var watch = System.Diagnostics.Stopwatch.StartNew();
        bool cachedFirst = _winningRoutes.TryGetValue(dc, out var cached);
        IPAddress[] ips = [];
        using (var dns = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            dns.CancelAfter(cachedFirst ? 350 : 1000);
            try { ips = await Dns.GetHostAddressesAsync(wsHost, AddressFamily.InterNetwork, dns.Token); }
            catch (SocketException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        ct.ThrowIfCancellationRequested();
        var unique = Routes(dc, ips.Where(ip=>Allowed(ip,443)).ToArray(), cachedFirst ? cached : null);
        if (unique.Length == 0)
        {
            if (_loggedDcErr.TryAdd(dc, true))
                EmitLog(UiText.Format($"[TG-WS] DC{dc}: DNS не вернул IPv4, прямой TCP."));
            return null;
        }
        var errors = new string?[unique.Length];
        var result = await RaceAsync(unique.Length, async (i, token) =>
        {
            var r = unique[i];
            var (ws, error) = await TryOpenWsDetailedAsync(wsHost, r.Ip, r.Sni, token);
            if (ws == null && !token.IsCancellationRequested)
                errors[i] = $"{r.Ip}/{r.Sni}: {error}";
            return ws;
        }, ct);

        if (result.Socket != null)
        {
            var route = unique[result.Index];
            _winningRoutes[dc] = route;
            if (_loggedDcErr.TryRemove(dc, out _)) _loggedDcOk.TryRemove(dc, out _);
            if (_loggedDcOk.TryAdd(dc, true) || watch.ElapsedMilliseconds >= 1000)
                EmitLog(UiText.Format($"[TG-WS] DC{dc} через {route.Ip} (SNI: {route.Sni}), WebSocket за {watch.ElapsedMilliseconds} мс."));
            return result.Socket;
        }
        if (cachedFirst)
            _winningRoutes.TryRemove(new KeyValuePair<int, (IPAddress, string)>(dc, cached));
        ct.ThrowIfCancellationRequested();
        var lastError = string.Join("; ", errors.Where(e => e != null));
        if (_loggedDcErr.TryAdd(dc, true))
            EmitLog(UiText.Format($"[TG-WS] DC{dc}: за {watch.ElapsedMilliseconds} мс нет WebSocket ({lastError}), прямой TCP."));
        return null;
    }

    internal static async Task<(int Index, ClientWebSocket? Socket)> RaceAsync(
        int count, Func<int, CancellationToken, Task<ClientWebSocket?>> connect, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new Dictionary<Task<ClientWebSocket?>, int>();
        int next = 0;
        Task? delay = null;
        try
        {
            while (pending.Count > 0 || next < count)
            {
                ct.ThrowIfCancellationRequested();
                if (pending.Count == 0 || delay?.IsCompleted == true)
                {
                    int index = next++;
                    pending[connect(index, stop.Token)] = index;
                    delay = next < count ? Task.Delay(200, stop.Token) : null;
                }
                var ready = await Task.WhenAny(pending.Keys.Cast<Task>().Concat(delay == null ? [] : new[] { delay }));
                if (ready == delay) continue;
                var attempt = (Task<ClientWebSocket?>)ready;
                pending.Remove(attempt, out int id);
                var socket = await attempt;
                if (socket == null) continue;
                if (!ct.IsCancellationRequested) return (id, socket);
                socket.Dispose();
                ct.ThrowIfCancellationRequested();
            }
            return (-1, null);
        }
        finally
        {
            stop.Cancel();
            foreach (var attempt in pending.Keys) _ = DisposeLateAsync(attempt);
        }
    }

    private static async Task DisposeLateAsync(Task<ClientWebSocket?> attempt)
    {
        try { (await attempt)?.Dispose(); }
        catch (Exception) { /* Проигравшее подключение уже отменено. */ }
    }

    private async Task<(ClientWebSocket? Ws, string? Error)> TryOpenWsDetailedAsync(
        string wsHost,
        IPAddress ip,
        string sni,
        CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol("binary");
        ws.Options.HttpVersion = HttpVersion.Version11;
        ws.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        ws.Options.SetRequestHeader("Origin", "https://web.telegram.org");
        ws.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            // Схема ws:// передаёт Host: kwsN.web.telegram.org, а TLS с нужным SNI поднимает наш ConnectCallback на порту 443
            var invoker = GetInvoker(ip, sni, ct);
            await ws.ConnectAsync(new Uri($"ws://{wsHost}/apiws"), invoker, timeoutCts.Token);
            return (ws, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ws.Dispose();
            return (null, UiText.Get("тайм-аут 4 с"));
        }
        catch (Exception ex)
        {
            ws.Dispose();
            return (null, ex.InnerException?.Message ?? ex.Message);
        }
    }

    private static async Task BridgeTcpAndWsAsync(NetworkStream tcp, ClientWebSocket ws, CancellationToken ct)
    {
        using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linkCts.Token;

        async Task TcpToWsAsync()
        {
            var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(32768);
            try
            {
                while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    int n = await tcp.ReadAsync(buf, token);
                    if (n <= 0) break;
                    await ws.SendAsync(buf.AsMemory(0, n), WebSocketMessageType.Binary, endOfMessage: true, token);
                }
            }
            catch { }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buf, clearArray: true);
                linkCts.Cancel();
            }
        }

        async Task WsToTcpAsync()
        {
            var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(32768);
            try
            {
                while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var res = await ws.ReceiveAsync(buf.AsMemory(), token);
                    if (res.MessageType == WebSocketMessageType.Close) break;
                    if (res.Count > 0)
                        await tcp.WriteAsync(buf.AsMemory(0, res.Count), token);
                }
            }
            catch { }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buf, clearArray: true);
                linkCts.Cancel();
            }
        }

        await Task.WhenAll(TcpToWsAsync(), WsToTcpAsync());
    }

    private async Task RelayDirectTcpAsync(
        NetworkStream clientStream,
        string host,
        int port,
        ReadOnlyMemory<byte> firstChunk,
        bool notifyDirect,
        CancellationToken ct)
    {
        using var remote = new TcpClient { NoDelay = true };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        if (!IPAddress.TryParse(host, out var parsedIp) || !Allowed(parsedIp,port)) return;
        await remote.ConnectAsync(parsedIp, port, timeoutCts.Token);

        await using var remoteStream = remote.GetStream();
        await remoteStream.WriteAsync(firstChunk, ct);
        RelayOpened(ct);
        try
        {
            if (notifyDirect && !ct.IsCancellationRequested && FirstDirectNotice())
                EmitLog(UiText.Get("[TG-WS] Для части соединений Telegram используется прямой TCP."));

            using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var t1 = CopySafeAsync(clientStream, remoteStream, linkCts);
            var t2 = CopySafeAsync(remoteStream, clientStream, linkCts);
            await Task.WhenAll(t1, t2);
        }
        finally { RelayClosed(ct); }
    }

    private static async Task CopySafeAsync(Stream src, Stream dst, CancellationTokenSource cts)
    {
        try { await src.CopyToAsync(dst, 32768, cts.Token).ConfigureAwait(false); }
        catch { }
        finally { cts.Cancel(); }
    }

    private static bool TryExtractDc(byte[] init, string dstHost, out int dc)
    {
        dc = 0;

        try
        {
            using var aes = Aes.Create();
            aes.Key = init[8..40];

            var counter = init[40..56];
            int carry = 3;
            for (int i = 15; i >= 0 && carry > 0; i--)
            {
                int sum = counter[i] + carry;
                counter[i] = (byte)(sum & 0xFF);
                carry = sum >> 8;
            }

            byte[] keystream = aes.EncryptEcb(counter, PaddingMode.None);
            Span<byte> dec = stackalloc byte[8];
            for (int i = 0; i < 8; i++)
                dec[i] = (byte)(init[56 + i] ^ keystream[8 + i]);

            uint proto = BinaryPrimitives.ReadUInt32LittleEndian(dec[..4]);
            if (proto is 0xEFEFEFEF or 0xEEEEEEEE or 0xDDDDDDDD)
            {
                short rawDc = BinaryPrimitives.ReadInt16LittleEndian(dec[4..6]);
                int absDc = Math.Abs((int)rawDc);
                if (absDc is >= 1 and <= 5)
                {
                    dc = absDc;
                    return true;
                }
                if (absDc == 203)
                {
                    dc = 2;
                    return true;
                }
            }
        }
        catch { }

        if (dstHost.StartsWith("149.154.175.5", StringComparison.Ordinal) || dstHost.StartsWith("2001:b28:f23d:f001:", StringComparison.OrdinalIgnoreCase)) { dc = 1; return true; }
        if (dstHost.StartsWith("149.154.167.4", StringComparison.Ordinal) || dstHost.StartsWith("149.154.167.5", StringComparison.Ordinal) || dstHost.StartsWith("149.154.167.220", StringComparison.Ordinal) ||
            dstHost.StartsWith("95.161.76.", StringComparison.Ordinal) || dstHost.StartsWith("91.105.192.", StringComparison.Ordinal) || dstHost.StartsWith("2001:67c:4e8:f002:", StringComparison.OrdinalIgnoreCase)) { dc = 2; return true; }
        if (dstHost.StartsWith("149.154.175.10", StringComparison.Ordinal) || dstHost.StartsWith("2001:b28:f23d:f003:", StringComparison.OrdinalIgnoreCase)) { dc = 3; return true; }
        if (dstHost.StartsWith("149.154.167.9", StringComparison.Ordinal) || dstHost.StartsWith("91.108.4.", StringComparison.Ordinal) || dstHost.StartsWith("91.108.5.", StringComparison.Ordinal) ||
            dstHost.StartsWith("91.108.6.", StringComparison.Ordinal) || dstHost.StartsWith("91.108.7.", StringComparison.Ordinal) || dstHost.StartsWith("2001:67c:4e8:f004:", StringComparison.OrdinalIgnoreCase)) { dc = 4; return true; }
        if (dstHost.StartsWith("91.108.56.", StringComparison.Ordinal) || dstHost.StartsWith("91.108.57.", StringComparison.Ordinal) || dstHost.StartsWith("91.108.58.", StringComparison.Ordinal) ||
            dstHost.StartsWith("91.108.59.", StringComparison.Ordinal) || dstHost.StartsWith("2001:b28:f23f:f005:", StringComparison.OrdinalIgnoreCase)) { dc = 5; return true; }

        return false;
    }

    private static bool IsHttpPrefix(ReadOnlySpan<byte> prefix) =>
        prefix.StartsWith("GET "u8) || prefix.StartsWith("POST"u8) || prefix.StartsWith("HEAD"u8) ||
        prefix.StartsWith("HTTP"u8) || prefix.StartsWith("CONN"u8);

    private static async Task<int> ReadInitialChunkAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));

        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cts.Token);
            if (n <= 0) break;
            total += n;

            if (total >= 4)
            {
                if (IsHttpPrefix(buffer))
                    break;
            }
        }
        return total;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private void EmitLog(string line)
    {
        LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {line}");
    }

    public void Dispose() => Stop();
}
