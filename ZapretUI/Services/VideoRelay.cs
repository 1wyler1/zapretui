using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace ZapretUI.Services;

// A loopback-only CONNECT relay. TLS stays end-to-end. No URLs, keys or contents are logged.
internal sealed class VideoRelay : IDisposable
{
    internal const string Pattern = @"^rr?[0-9]+---sn-[a-z0-9-]+[.]googlevideo[.]com$";
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(120);
    private static readonly byte[] BadGatewayReply =
        "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
    private static readonly byte[] EstablishedReply =
        "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sessionGate = new();
    private CancellationTokenSource _session;
    private readonly SemaphoreSlim _slots = new(128);
    private readonly Action<string> _log;
    private readonly VideoHealth _health = new();
    private bool _disposed;
    internal int Port { get; }

    internal VideoRelay(Action<string> log)
    {
        _log = log;
        _session = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _listener.ExclusiveAddressUse = true;
        try { _listener.Start(64); }
        catch { _session.Dispose(); _listener.Dispose(); _stop.Dispose(); throw; }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = ListenAsync(_stop.Token);
    }

    // Abort stale tunnels from a previous strategy and start with a clean health table
    // without changing the local proxy port (avoids WinINet PAC churn).
    internal void ResetSession()
    {
        CancellationTokenSource? previous = null;
        lock (_sessionGate)
        {
            if (_disposed) return;
            previous = _session;
            _session = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        }
        _health.Reset();
        try { previous.Cancel(); } catch (ObjectDisposedException) { }
        previous.Dispose();
    }

    private CancellationToken CurrentSessionToken()
    {
        lock (_sessionGate)
        {
            return _disposed ? new CancellationToken(canceled: true) : _session.Token;
        }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var socket = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) { socket.Dispose(); continue; }
                if (!_slots.Wait(0, CancellationToken.None))
                    _ = RejectBusyAsync(socket, ct);
                else
                    _ = HandleAsync(socket, CurrentSessionToken());
            }
            catch (Exception) when (ct.IsCancellationRequested) { break; }
            catch (SocketException)
            {
                try { await Task.Delay(150, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    // Always reply with 502 instead of dropping TCP silently so Chromium never marks 127.0.0.1:<port>
    // as a dead proxy and falls back to DIRECT for 5 minutes.
    private static async Task RejectBusyAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(1000);
            try { await client.GetStream().WriteAsync(BadGatewayReply, limit.Token).ConfigureAwait(false); }
            catch { }
        }
    }

    internal static string? Destination(string line)
    {
        var words = line.Split(' ');
        if (line.Any(c=>c<32 || c>126) || words.Length != 3 || words[0] != "CONNECT" || words[2] is not ("HTTP/1.1" or "HTTP/1.0")
            || !words[1].EndsWith(":443", StringComparison.Ordinal)) return null;
        string host = words[1][..^4].ToLowerInvariant();
        return host.Length <= 79 && Regex.IsMatch(host, Pattern, RegexOptions.CultureInvariant) ? host : null;
    }

    internal static bool PublicAddress(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b.Length == 16)
            return (b[0] & 0xe0) == 0x20 && b is not [0x20,0x02,..] and not [0x20,0x01,0,0,..] and not [0x20,0x01,0xd,0xb8,..];
        return b is not [0 or 10 or 127 or >=224,..] and not [100,>=64 and <=127,..]
            and not [169,254,..] and not [172,>=16 and <=31,..] and not [192,168,..]
            and not [192,0,0 or 2,..] and not [198,18 or 19,..] and not [198,51,100,..] and not [203,0,113,..];
    }

    private async Task HandleAsync(TcpClient client, CancellationToken sessionStop)
    {
        try
        {
            using (client)
            using (var upstream = new TcpClient())
            using (var life = CancellationTokenSource.CreateLinkedTokenSource(sessionStop))
            {
            life.CancelAfter(5000);
            var ct = life.Token;
            client.NoDelay = true;
            var browser = client.GetStream();
            var header = new byte[8192];
            int count = 0, split;
            do
            {
                if (count == header.Length)
                {
                    await TryWriteBadGatewayAsync(browser, sessionStop).ConfigureAwait(false);
                    return;
                }
                int n = await browser.ReadAsync(header.AsMemory(count), ct).ConfigureAwait(false);
                if (n == 0) return;
                count += n;
                split = header.AsSpan(0,count).IndexOf("\r\n\r\n"u8);
            } while (split < 0);
            int lineEnd = header.AsSpan(0, split + 2).IndexOf("\r\n"u8);
            string? host = Destination(Encoding.ASCII.GetString(header, 0, lineEnd));
            if (host == null || _health.Skip(host, Environment.TickCount64))
            {
                await TryWriteBadGatewayAsync(browser, sessionStop).ConfigureAwait(false);
                return;
            }

            long start = Environment.TickCount64;
            IPAddress[] usable;
            try
            {
                var addresses = await ProbeDns.ResolveAsync(host, ct).ConfigureAwait(false);
                usable = addresses.Where(PublicAddress).OrderBy(ip => ip.AddressFamily != AddressFamily.InterNetwork).ToArray();
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or IOException && !sessionStop.IsCancellationRequested)
            {
                usable = [];
            }

            if (usable.Length == 0)
            {
                await TryWriteBadGatewayAsync(browser, sessionStop).ConfigureAwait(false);
                return;
            }

            try
            {
                await upstream.ConnectAsync(usable, 443, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or IOException && !sessionStop.IsCancellationRequested)
            {
                await TryWriteBadGatewayAsync(browser, sessionStop).ConfigureAwait(false);
                if (_health.Stall(host, Environment.TickCount64, start) is { } pause)
                {
                    _log(pause ? UiText.Get("[YT] Повторный сбой видеосервера. Пропускаю ") + host + UiText.Get(" до 12 с.")
                               : UiText.Get("[YT] Сбой видеосервера (TCP). Повторный выбор сервера · ") + host);
                }
                return;
            }

            // Allow extra time for slow TCP or TLS handshakes.
            long connectMs = Environment.TickCount64 - start;
            upstream.NoDelay = true;
            var server = upstream.GetStream();
            await browser.WriteAsync(EstablishedReply, ct).ConfigureAwait(false);

            var watch = new VideoStart();
            long firstReplyMs = -1;
            int browserClosed = 0;
            int tlsAlert = 0;
            var timer = new Timer(_ =>
            {
                if (ct.IsCancellationRequested || !watch.Expire()) return;
                bool? pause = _health.Stall(host, Environment.TickCount64, start);
                if (pause == null)
                {
                    watch.ReleaseProtection();
                    return;
                }
                try { life.Cancel(); }
                catch (ObjectDisposedException) { return; }
                _log(pause.Value ? UiText.Get("[YT] Повторная задержка. Пропускаю ") + host + UiText.Get(" до 12 с.")
                           : UiText.Get("[YT] Задержка видеосервера. Повторный выбор сервера · ") + host);
            }, null, Timeout.Infinite, Timeout.Infinite);

            try
            {
                if (count > split + 4)
                {
                    int extra = count - (split + 4);
                    if (watch.Send(extra))
                        timer.Change(watch.IsHandshakeArmed ? VideoStart.HandshakeBudget(connectMs)
                            : VideoStart.Budget(connectMs, Volatile.Read(ref firstReplyMs)), Timeout.Infinite);
                    await server.WriteAsync(header.AsMemory(split + 4, extra), ct).ConfigureAwait(false);
                }
                life.CancelAfter(IdleTimeout);

                async Task Copy(NetworkStream from, NetworkStream to, bool incoming)
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent(32768);
                    bool firstChunk = true;
                    try
                    {
                        while (true)
                        {
                            int n;
                            try
                            {
                                n = await from.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
                            }
                            catch (Exception e) when (e is IOException or SocketException && !ct.IsCancellationRequested)
                            {
                                if (!incoming) Volatile.Write(ref browserClosed, 1);
                                return;
                            }
                            if (n == 0)
                            {
                                if (!incoming) Volatile.Write(ref browserClosed, 1);
                                return;
                            }
                            if (!ct.IsCancellationRequested) life.CancelAfter(IdleTimeout);
                            if (incoming)
                            {
                                if (firstChunk && VideoStart.IsFatalTlsAlert(buf.AsSpan(0, n)))
                                    Volatile.Write(ref tlsAlert, 1);
                                firstChunk = false;
                                long now = Environment.TickCount64;
                                if (Volatile.Read(ref firstReplyMs) < 0)
                                    Volatile.Write(ref firstReplyMs, now - start);
                                var (disarmed, firstStream) = watch.Receive(n);
                                if (disarmed) timer.Change(Timeout.Infinite, Timeout.Infinite);
                                if (firstStream) _health.Success(host, start, now);
                            }
                            else
                            {
                                if (!watch.Done && VideoStart.IsFatalTlsAlert(buf.AsSpan(0, n)))
                                    Volatile.Write(ref tlsAlert, 1);
                                if (watch.Send(n))
                                {
                                    int deadline = watch.IsHandshakeArmed
                                        ? VideoStart.HandshakeBudget(connectMs)
                                        : VideoStart.Budget(connectMs, Volatile.Read(ref firstReplyMs));
                                    timer.Change(deadline, Timeout.Infinite);
                                }
                            }
                            await to.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buf, clearArray: true); }
                }
                var up = Copy(browser, server, false);
                var down = Copy(server, browser, true);
                await Task.WhenAny(up, down).ConfigureAwait(false);
                timer.Change(Timeout.Infinite, Timeout.Infinite);
                bool hadAlert = Volatile.Read(ref tlsAlert) != 0;
                bool serverDropped = hadAlert ||
                    (down.IsCompleted && Volatile.Read(ref browserClosed) == 0);
                if (!ct.IsCancellationRequested && serverDropped && watch.FailPending(hadAlert))
                {
                    if (_health.Stall(host, Environment.TickCount64, start) is { } pause)
                    {
                        _log(pause ? UiText.Get("[YT] Повторный сбой видеосервера. Пропускаю ") + host + UiText.Get(" до 12 с.")
                                   : UiText.Get("[YT] Сбой видеосервера (разрыв/TLS). Повторный выбор сервера · ") + host);
                    }
                }
                life.Cancel();
                await Task.WhenAll(up, down).ConfigureAwait(false);
            }
            finally
            {
                await timer.DisposeAsync().ConfigureAwait(false);
            }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally { _slots.Release(); }
    }

    private static async Task TryWriteBadGatewayAsync(NetworkStream browser, CancellationToken stop)
    {
        if (stop.IsCancellationRequested) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(1000);
        try { await browser.WriteAsync(BadGatewayReply, limit.Token).ConfigureAwait(false); }
        catch { }
    }

    public void Dispose()
    {
        CancellationTokenSource? session = null;
        lock (_sessionGate)
        {
            if (_disposed) return;
            _disposed = true;
            session = _session;
        }
        _stop.Cancel();
        _listener.Stop();
        session?.Dispose();
        _stop.Dispose();
    }
}

// Track TLS handshake stalls (ClientHello sent with no ServerHello) and encrypted request stalls
// over an opaque TLS tunnel, including reused keep-alive sockets and TLS 1.3 resumption (~200 B).
// Never time idle TCP preconnects, idle post-handshake preconnects, TLS Finished frames or 204/SABR replies.
internal sealed class VideoStart
{
    private const int HandshakeSendBytes = 100;
    private const int HandshakeReplyBytes = 150;
    private const int RequestBurstBytes = 256;
    private const int ReplyAckBytes = 64;
    private const int MediaBytes = 12288;
    private const int Idle = 0, HandshakeArmed = 1, RequestArmed = 2, TimedOut = 3;

    private readonly object _gate = new();
    private long _recvTotal;
    private int _handshakeSent, _pendingSent, _burstRecv, _state;
    private bool _streamed;

    internal static int HandshakeBudget(long connectMs) =>
        (int)Math.Clamp(1200L + 6L * Math.Max(0L, connectMs), 1500L, 4000L);

    internal static int Budget(long connectMs, long firstReplyMs) =>
        firstReplyMs < 0 ? 3000 :
        (int)Math.Clamp(900L + 5L * Math.Max(connectMs, firstReplyMs), 1100L, 4500L);

    internal static bool IsFatalTlsAlert(ReadOnlySpan<byte> data) =>
        data.Length >= 7 && data[0] == 0x15 && data[1] == 0x03 &&
        data[2] is >= 0x01 and <= 0x04 && data[3] == 0x00 && data[4] == 0x02 && data[5] == 0x02;

    internal bool Done { get { lock (_gate) return _streamed; } }
    internal bool IsHandshakeArmed { get { lock (_gate) return _state == HandshakeArmed; } }

    // Arm on TLS ClientHello (>= 100 B before ServerHello) or on an application request (>= 256 B after ServerHello).
    internal bool Send(int n)
    {
        if (n <= 0) return false;
        lock (_gate)
        {
            if (_state == TimedOut) return false;
            if (_recvTotal < HandshakeReplyBytes)
            {
                _handshakeSent = Math.Min(_handshakeSent + n, HandshakeSendBytes);
                if (_handshakeSent < HandshakeSendBytes || _state != Idle) return false;
                _state = HandshakeArmed;
                return true;
            }
            _pendingSent = Math.Min(_pendingSent + n, RequestBurstBytes);
            if (_pendingSent < RequestBurstBytes || _state != Idle) return false;
            _burstRecv = 0;
            _state = RequestArmed;
            return true;
        }
    }

    // Disarm handshake when ServerHello (>= 150 B) arrives, and disarm requests as soon as the server
    // sends a real reply (>= 64 B) so small completed 204/SABR responses never false-timeout.
    internal (bool Disarmed, bool FirstStream) Receive(int n)
    {
        if (n <= 0) return (false, false);
        lock (_gate)
        {
            _recvTotal += n;
            bool disarmed = false;
            if (_state == HandshakeArmed)
            {
                if (_recvTotal >= HandshakeReplyBytes)
                {
                    _state = Idle;
                    _pendingSent = 0;
                    disarmed = true;
                }
            }
            else if (_state == RequestArmed)
            {
                _burstRecv += n;
                if (_burstRecv >= ReplyAckBytes)
                {
                    _state = Idle;
                    _pendingSent = 0;
                    disarmed = true;
                }
            }
            else if (_state == Idle && _recvTotal >= HandshakeReplyBytes && n >= ReplyAckBytes)
            {
                _pendingSent = 0;
            }
            else if (_state == TimedOut && (_burstRecv += n) >= ReplyAckBytes)
            {
                _state = Idle;
                _pendingSent = 0;
            }

            bool firstStream = false;
            if (!_streamed && _recvTotal >= MediaBytes)
            {
                _streamed = true;
                firstStream = true;
            }
            return (disarmed, firstStream);
        }
    }

    internal bool Expire()
    {
        lock (_gate)
        {
            if (_state is not (HandshakeArmed or RequestArmed)) return false;
            _state = TimedOut;
            return true;
        }
    }

    // True when the upstream server closed/reset or rejected TLS while a handshake or request reply was pending,
    // or when a fatal TLS alert terminated the connection before any media streamed.
    internal bool FailPending(bool fatalTlsAlert = false)
    {
        lock (_gate)
        {
            if (fatalTlsAlert && !_streamed && _state != TimedOut)
            {
                _state = TimedOut;
                return true;
            }
            if (_state is not (HandshakeArmed or RequestArmed)) return false;
            _state = TimedOut;
            return true;
        }
    }

    internal void ReleaseProtection()
    {
        lock (_gate)
        {
            if (_state == TimedOut)
            {
                _state = Idle;
                _pendingSent = 0;
            }
        }
    }
}

// Bounded per-host cooldown with short fallback protection. A new strategy session starts clean.
internal sealed class VideoHealth
{
    private const int MaxEntries = 32;
    private const int MaxActiveSkips = 4;
    private const long FirstSkipMs = 4500;
    private const long RepeatSkipMs = 12000;
    private const long RepeatWindowMs = 30000;
    private const long EntryTtlMs = 60000;
    private const long FallbackWindowMs = 2500;
    private const long FallbackGraceMs = 4000;

    private sealed class HostState
    {
        public long SkipUntil, LastStall;
        public int Fails;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastStalledHost;
    private long _lastGlobalStall;

    internal void Reset()
    {
        lock (_gate)
        {
            _hosts.Clear();
            _lastStalledHost = null;
            _lastGlobalStall = 0;
        }
    }

    // null means the server must not be put into cooldown (active fallback or widespread outage).
    internal bool? Stall(string host, long now, long? started = null)
    {
        lock (_gate)
        {
            Prune(now);
            bool knownStalled = _hosts.TryGetValue(host, out var existing) &&
                now >= existing.LastStall && now - existing.LastStall <= RepeatWindowMs;
            // Protect a healthy different host started right after a stall so fallback playback is never aborted.
            if (!knownStalled && _lastStalledHost != null && !_lastStalledHost.Equals(host, StringComparison.OrdinalIgnoreCase))
            {
                bool isFallback = started.HasValue
                    ? started.Value >= _lastGlobalStall && started.Value - _lastGlobalStall <= FallbackWindowMs
                    : now >= _lastGlobalStall && now - _lastGlobalStall <= FallbackGraceMs;
                if (isFallback) return null;
            }

            // Never blackhole everything if the user's whole network drops simultaneously.
            int activeOther = _hosts.Count(kv =>
                !kv.Key.Equals(host, StringComparison.OrdinalIgnoreCase) && now < kv.Value.SkipUntil);
            if (activeOther >= MaxActiveSkips) return null;

            if (existing is not { } state)
            {
                if (_hosts.Count >= MaxEntries)
                {
                    var oldest = _hosts.OrderBy(kv => kv.Value.LastStall).First().Key;
                    _hosts.Remove(oldest);
                }
                state = new HostState();
                _hosts[host] = state;
            }

            int fails = state.LastStall > 0 && now >= state.LastStall && now - state.LastStall <= RepeatWindowMs
                ? state.Fails + 1
                : 1;
            state.Fails = fails;
            state.LastStall = now;
            state.SkipUntil = now + (fails == 1 ? FirstSkipMs : RepeatSkipMs);

            _lastStalledHost = host;
            _lastGlobalStall = now;
            return fails > 1;
        }
    }

    internal bool Skip(string host, long now)
    {
        lock (_gate)
        {
            return _hosts.TryGetValue(host, out var state) && now < state.SkipUntil;
        }
    }

    internal void Success(string host, long started, long now)
    {
        lock (_gate)
        {
            if (_hosts.TryGetValue(host, out var state) && now >= state.SkipUntil)
                _hosts.Remove(host);

            // Once a fallback host delivers real media, clear fallback protection immediately
            // so the next video on another stalling server is never locked out.
            if (_lastStalledHost != null &&
                !_lastStalledHost.Equals(host, StringComparison.OrdinalIgnoreCase) &&
                started >= _lastGlobalStall)
            {
                _lastStalledHost = null;
            }
        }
    }

    private void Prune(long now)
    {
        if (_hosts.Count == 0) return;
        List<string>? expired = null;
        foreach (var (key, state) in _hosts)
        {
            if (now < state.LastStall || now - state.LastStall > EntryTtlMs)
                (expired ??= []).Add(key);
        }
        if (expired != null)
            foreach (var key in expired) _hosts.Remove(key);
    }
}
