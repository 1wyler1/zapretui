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
    private readonly TcpListener _pageListener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sessionGate = new();
    private Session _session;
    private readonly SemaphoreSlim _slots = new(128);
    private readonly SemaphoreSlim _pageSlots = new(32);
    private readonly Action<string> _log;
    private bool _disposed;
    internal int Port { get; }
    internal int PagePort { get; }
    // PAC is shared by all processes. An EXE-only VPN rule can only see the
    // original browser if it connects itself, not through this loopback port.
    internal int PageRoute(bool appRouting) => appRouting ? 0 : PagePort;
    internal volatile bool PagesPaused;

    internal readonly record struct Metrics(long Connections, long DnsFailures, long TcpFailures,
        long NoReply, long Recovered, long Repeats, long LargeReplies, long PartialPauses, long SharedDns,
        long RetryAdmissions, long RetryResponses, long HandshakeTimeouts,
        long PageConnections, long PageDnsFailures, long PageTcpFailures);

    // Nothing identifying a site or a video leaves this connection/session boundary.
    private sealed class Session : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        internal readonly CancellationToken Token;
        internal readonly VideoDns Dns;
        internal readonly VideoDns PageDns;
        internal readonly VideoHealth Health = new();
        internal readonly VideoStallSample Stalls = new();
        internal long Connections, DnsFailures, TcpFailures, NoReply, Recovered, Repeats, LargeReplies, PartialPauses;
        internal long RetryAdmissions, RetryResponses, HandshakeTimeouts;
        internal long PageConnections, PageDnsFailures, PageTcpFailures;

        internal Session()
        {
            Token = _stop.Token;
            Dns = new VideoDns(Token);
            PageDns = new VideoDns(Token);
        }

        internal Metrics Snapshot() => new(Interlocked.Read(ref Connections), Interlocked.Read(ref DnsFailures),
            Interlocked.Read(ref TcpFailures), Interlocked.Read(ref NoReply), Interlocked.Read(ref Recovered),
            Interlocked.Read(ref Repeats), Interlocked.Read(ref LargeReplies), Interlocked.Read(ref PartialPauses),
            Dns.SharedCount, Interlocked.Read(ref RetryAdmissions), Interlocked.Read(ref RetryResponses),
            Interlocked.Read(ref HandshakeTimeouts), Interlocked.Read(ref PageConnections),
            Interlocked.Read(ref PageDnsFailures), Interlocked.Read(ref PageTcpFailures));

        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }

    internal Metrics Snapshot() { lock (_sessionGate) return _session.Snapshot(); }
    internal VideoStallSample.Endpoint? RecentStall()
    {
        lock (_sessionGate) return _session.Stalls.Recent(Environment.TickCount64);
    }

    internal VideoRelay(Action<string> log)
    {
        _log = log;
        _session = new Session();
        try
        {
            _listener.ExclusiveAddressUse = _pageListener.ExclusiveAddressUse = true;
            _listener.Start(64);
            _pageListener.Start(32);
        }
        catch { _session.Dispose(); _listener.Dispose(); _pageListener.Dispose(); _stop.Dispose(); throw; }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        PagePort = ((IPEndPoint)_pageListener.LocalEndpoint).Port;
        _ = ListenAsync(_listener, _slots, false, _stop.Token);
        _ = ListenAsync(_pageListener, _pageSlots, true, _stop.Token);
    }

    // Abort stale tunnels from a previous strategy and start with a clean health table
    // without changing the local proxy port (avoids WinINet PAC churn).
    internal void ResetSession()
    {
        Session previous;
        lock (_sessionGate)
        {
            if (_disposed) return;
            previous = _session;
            _session = new Session();
        }
        previous.Dispose();
    }

    private async Task ListenAsync(TcpListener listener, SemaphoreSlim slots, bool page, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var socket = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) { socket.Dispose(); continue; }
                if (!slots.Wait(0, CancellationToken.None))
                    _ = RejectBusyAsync(socket, ct);
                else
                {
                    Session session;
                    lock (_sessionGate) session = _session;
                    _ = HandleAsync(socket, session, slots, page);
                }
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

    internal static string? Destination(string line, bool page = false)
    {
        var words = line.Split(' ');
        if (line.Any(c=>c<32 || c>126) || words.Length != 3 || words[0] != "CONNECT" || words[2] is not ("HTTP/1.1" or "HTTP/1.0")
            || !words[1].EndsWith(":443", StringComparison.Ordinal)) return null;
        string host = words[1][..^4].ToLowerInvariant();
        return (page ? YouTubePage.Allowed(host) : IsMediaHost(host)) ? host : null;
    }

    internal static bool IsMediaHost(string host) =>
        host.Length <= 79 && Regex.IsMatch(host, Pattern, RegexOptions.CultureInvariant);

    // A bare youtube.com excludes both page hosts. Exact rules match one host.
    // ^googlevideo.com does not match individual media subdomains.
    internal static string[] MediaExclusions(string text)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in text.Split('\n'))
        {
            string value = line.Split('#', 2)[0].Trim().TrimEnd('.').ToLowerInvariant();
            if (value == "googlevideo.com") return [value];
            if (value == "youtube.com") result.Add("www.youtube.com");
            if (value.StartsWith('^')) value = value[1..];
            if (IsMediaHost(value) || YouTubePage.Allowed(value)) result.Add(value);
        }
        return result.OrderBy(x => x, StringComparer.Ordinal).ToArray();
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

    private async Task HandleAsync(TcpClient client, Session session, SemaphoreSlim slots, bool page)
    {
        var sessionStop = session.Token;
        var health = session.Health;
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
            string? host = Destination(Encoding.ASCII.GetString(header, 0, lineEnd), page);
            if (host == null || (page && PagesPaused))
            {
                await TryWriteBadGatewayAsync(browser, sessionStop).ConfigureAwait(false);
                return;
            }
            bool retry = false;
            if (!page) Interlocked.Increment(ref session.Connections);
            long start = Environment.TickCount64;
            if (!page && health.Skip(host, start, out retry))
            {
                Interlocked.Increment(ref session.Repeats);
                await TryWriteBadGatewayAsync(browser, sessionStop).ConfigureAwait(false);
                return;
            }
            if (retry) Interlocked.Increment(ref session.RetryAdmissions);

            // Header time includes speculative connections. It must not use up the
            // budget for DNS or make the remaining TCP attempt look like a failure.
            life.CancelAfter(Timeout.Infinite);
            IPAddress[] usable;
            try
            {
                var addresses = await (page ? session.PageDns : session.Dns).ResolveAsync(host, ct).ConfigureAwait(false);
                usable = addresses.Where(PublicAddress).OrderBy(ip => ip.AddressFamily != AddressFamily.InterNetwork).ToArray();
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or IOException && !sessionStop.IsCancellationRequested)
            {
                usable = [];
            }

            if (usable.Length == 0)
            {
                if (!sessionStop.IsCancellationRequested)
                {
                    if (page) Interlocked.Increment(ref session.PageDnsFailures);
                    else Interlocked.Increment(ref session.DnsFailures);
                }
                await TryWriteBadGatewayAsync(browser, sessionStop).ConfigureAwait(false);
                return;
            }

            var tcpStart = Environment.TickCount64;
            life.CancelAfter(usable.Length > 1 ? 4000 : 3000);
            try
            {
                await upstream.ConnectAsync(usable, 443, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or IOException && !sessionStop.IsCancellationRequested)
            {
                if (page)
                {
                    Interlocked.Increment(ref session.PageTcpFailures);
                    await TryWriteBadGatewayAsync(browser, sessionStop).ConfigureAwait(false);
                    return;
                }
                Interlocked.Increment(ref session.TcpFailures);
                var failed = health.Stall(host, Environment.TickCount64, start, retry);
                await TryWriteBadGatewayAsync(browser, sessionStop).ConfigureAwait(false);
                if (failed is { } pause)
                {
                    _log(pause ? UiText.Get("[YT] Повторный сбой видеосервера. Пропускаю ") + host + UiText.Get(" до 12 с.")
                               : UiText.Get("[YT] Сбой видеосервера (TCP). Повторный выбор сервера · ") + host);
                }
                return;
            }

            long connectMs = Environment.TickCount64 - tcpStart;
            var peer = (upstream.Client.RemoteEndPoint as IPEndPoint)?.Address;
            life.CancelAfter(IdleTimeout);
            upstream.NoDelay = true;
            var server = upstream.GetStream();
            await browser.WriteAsync(EstablishedReply, ct).ConfigureAwait(false);

            if (page)
            {
                Interlocked.Increment(ref session.PageConnections);
                await YouTubePage.ForwardAsync(browser, server, header.AsMemory(split + 4, count - split - 4),
                    life, IdleTimeout).ConfigureAwait(false);
                return;
            }

            var watch = new VideoStart();
            var records = new VideoRecordProgress();
            long firstSent = -1, requestStarted = start, due = -1;
            int budget = VideoStart.Budget(connectMs, -1);
            bool awaitingTail = false, terminalClose = false;
            int browserClosed = 0;
            int tlsAlert = 0;
            Timer timer = null!;
            timer = new Timer(CheckTimeout, null, Timeout.Infinite, Timeout.Infinite);
            // A callback queued for an earlier request can run after a reply and re-arm.
            // Publish the deadline and the corresponding watch state in one critical section.
            void Sent(int n)
            {
                lock (watch)
                {
                    if (terminalClose || ct.IsCancellationRequested) return;
                    long now = Environment.TickCount64;
                    if (firstSent < 0) firstSent = now;
                    if (!watch.Send(n)) return;
                    requestStarted = now;
                    int wait = watch.IsHandshakeArmed
                        ? VideoStart.WithSetupAllowance(VideoStart.HandshakeBudget(connectMs),
                            VideoStart.HandshakeBudget(tcpStart - start + connectMs))
                        : retry ? Math.Max(2600, budget) : watch.Done ? Math.Max(1800, budget) : budget;
                    due = now + wait;
                    timer.Change(wait, Timeout.Infinite);
                }
            }

            void CheckTimeout(object? unused)
            {
                bool? pause;
                lock (watch)
                {
                    long now = Environment.TickCount64;
                    if (ct.IsCancellationRequested || due < 0 || !watch.Waiting) return;
                    if (now < due)
                    {
                        timer.Change(due - now, Timeout.Infinite);
                        return;
                    }
                    // A previous video's final failure can overlap the next video's
                    // first request. A fast socket with no TLS bytes has already
                    // had its full handshake budget. Do not add a second grace period.
                    bool silent = watch.SilentFastHandshake(connectMs);
                    int grace = watch.SilentGrace(connectMs, now - requestStarted);
                    var decision = health.Decide(host, now, requestStarted, grace == 0, retry);
                    if (decision.RetryMs > 0)
                    {
                        int remaining = Math.Min(grace, decision.RetryMs);
                        due = now + remaining;
                        timer.Change(remaining, Timeout.Infinite);
                        return;
                    }
                    due = -1;
                    bool handshake = watch.IsHandshakeArmed;
                    if (!watch.Expire()) return;
                    if (!decision.Close)
                    {
                        watch.ReleaseProtection();
                        return;
                    }
                    terminalClose = true;
                    pause = decision.Repeat;
                    if (silent && pause.HasValue && !retry && peer != null)
                        session.Stalls.Observe(host, peer, now, requestStarted);
                    if (handshake) Interlocked.Increment(ref session.HandshakeTimeouts);
                    if (awaitingTail) Interlocked.Increment(ref session.PartialPauses);
                    else Interlocked.Increment(ref session.NoReply);
                    if (pause == null) Interlocked.Increment(ref session.Repeats);
                }
                try { life.Cancel(); }
                catch (ObjectDisposedException) { return; }
                if (pause == null) return;
                _log(pause.Value ? UiText.Get("[YT] Повторная задержка. Пропускаю ") + host + UiText.Get(" до 12 с.")
                           : UiText.Get("[YT] Задержка видеосервера. Повторный выбор сервера · ") + host);
            }

            try
            {
                if (count > split + 4)
                {
                    int extra = count - (split + 4);
                    Sent(extra);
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
                                long now = Environment.TickCount64;
                                lock (watch)
                                {
                                    if (terminalClose || ct.IsCancellationRequested) return;
                                    if (firstChunk)
                                    {
                                        if (VideoStart.IsFatalTlsAlert(buf.AsSpan(0, n)))
                                            Volatile.Write(ref tlsAlert, 1);
                                        firstChunk = false;
                                        long wire = firstSent < 0 ? now - start : connectMs + Math.Max(0, now - firstSent);
                                        budget = VideoStart.WithSetupAllowance(VideoStart.Budget(connectMs, wire),
                                            VideoStart.Budget(tcpStart - start + connectMs, now - start));
                                    }
                                    bool incomplete = !watch.Done && records.Feed(buf.AsSpan(0, n));
                                    var (disarmed, substantial) = watch.Receive(n, incomplete);
                                    awaitingTail = incomplete && watch.WaitingForBody;
                                    if (awaitingTail)
                                    {
                                        // Refresh only while an actual record is incomplete. A whole
                                        // short reply can legitimately be the last one on the socket.
                                        int wait = Math.Max(retry ? 2600 : 2500, budget);
                                        due = now + wait;
                                        timer.Change(wait, Timeout.Infinite);
                                    }
                                    else if (disarmed)
                                    {
                                        due = -1;
                                        timer.Change(Timeout.Infinite, Timeout.Infinite);
                                    }
                                    if (substantial)
                                    {
                                        session.Stalls.Delivered(host, requestStarted);
                                        Interlocked.Increment(ref session.LargeReplies);
                                        if (health.Success(host, requestStarted, now, retry ? start : null))
                                            Interlocked.Increment(ref session.Recovered);
                                        if (retry)
                                        {
                                            Interlocked.Increment(ref session.RetryResponses);
                                            retry = false;
                                        }
                                    }
                                }
                            }
                            else
                            {
                                if (!watch.Done && VideoStart.IsFatalTlsAlert(buf.AsSpan(0, n)))
                                    Volatile.Write(ref tlsAlert, 1);
                                Sent(n);
                            }
                            try { await to.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false); }
                            catch (Exception e) when (e is IOException or SocketException)
                            {
                                // Writing to a closed tab is not an upstream reset.
                                if (incoming) Volatile.Write(ref browserClosed, 1);
                                return;
                            }
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buf, clearArray: true); }
                }
                var up = Copy(browser, server, false);
                var down = Copy(server, browser, true);
                await Task.WhenAny(up, down).ConfigureAwait(false);
                lock (watch)
                {
                    due = -1;
                    timer.Change(Timeout.Infinite, Timeout.Infinite);
                }
                bool hadAlert = Volatile.Read(ref tlsAlert) != 0;
                bool serverDropped = hadAlert ||
                    Volatile.Read(ref browserClosed) == 0;
                if (!ct.IsCancellationRequested && serverDropped && watch.FailPending(hadAlert))
                {
                    Interlocked.Increment(ref session.TcpFailures);
                    if (health.Stall(host, Environment.TickCount64, requestStarted, retry) is { } pause)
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
                life.Cancel();
                await timer.DisposeAsync().ConfigureAwait(false);
            }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally { slots.Release(); }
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
        Session session;
        lock (_sessionGate)
        {
            if (_disposed) return;
            _disposed = true;
            session = _session;
        }
        _stop.Cancel();
        _listener.Stop();
        _pageListener.Stop();
        session.Dispose();
        _stop.Dispose();
    }
}

// Only retain the last real public endpoint after a silent TLS timeout.
// The benchmark can use it after two independent incidents within this
// session. Never store a URL, a video ID or a list of visited hosts.
internal sealed class VideoStallSample
{
    internal sealed record Endpoint(string Host, IPAddress Address);
    private const int LifetimeMs = 120000;
    private readonly object _gate = new();
    private Endpoint? _latest;
    private long _time;
    private bool _confirmed;

    internal void Observe(string host, IPAddress address, long now, long? started = null)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (!VideoRelay.IsMediaHost(host) || !VideoRelay.PublicAddress(address)) return;
        lock (_gate)
        {
            if (now < _time || (started ?? now) < _time) return;
            _confirmed = _latest != null && now - _time < LifetimeMs;
            _latest = new(host, address);
            _time = now;
        }
    }

    internal void Delivered(string host, long started)
    {
        lock (_gate)
            if (started >= _time && _latest?.Host == host)
                _latest = null;
    }

    internal Endpoint? Recent(long now)
    {
        lock (_gate)
        {
            if (now - _time >= LifetimeMs) _latest = null;
            return _confirmed && now >= _time ? _latest : null;
        }
    }
}

// Only the five byte TLS record header is needed to tell a short completed reply
// from a truncated record. No payload buffering, decryption, or resynchronization.
internal sealed class VideoRecordProgress
{
    private int _header, _left, _length, _type;
    private bool _invalid;
    internal bool Feed(ReadOnlySpan<byte> data)
    {
        if (_invalid) return false;
        while (!data.IsEmpty)
        {
            if (_left > 0)
            {
                int n = Math.Min(data.Length, _left);
                _left -= n;
                data = data[n..];
                continue;
            }
            int b = data[0];
            data = data[1..];
            switch (_header++)
            {
                case 0:
                    _type = b;
                    _invalid = b is < 20 or > 23;
                    break;
                case 1: _invalid = b != 3; break;
                case 2: _invalid = b is < 1 or > 3; break;
                case 3: _length = b << 8; break;
                case 4:
                    _length |= b;
                    _left = _length;
                    _invalid = _length > 18432;
                    _header = 0;
                    break;
            }
            if (_invalid) return false;
        }
        return _left > 0 && _type == 23 && _length >= 1024;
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
    private bool _streamed, _responseWindow;
    private int _responseBytes;

    internal static int HandshakeBudget(long connectMs) =>
        (int)Math.Clamp(1200L + 6L * Math.Max(0L, connectMs), 1500L, 4000L);

    internal static int Budget(long connectMs, long firstReplyMs) =>
        firstReplyMs < 0 ? 3000 :
        (int)Math.Clamp(900L + 5L * Math.Max(connectMs, firstReplyMs), 1100L, 4500L);

    // Keep the normal budget on slow links. Limit only the extra time attributed
    // to DNS and browser preconnect idle time. Allow a healthy late 1.5 s reply.
    internal static int WithSetupAllowance(int wire, int elapsed) =>
        Math.Max(wire, Math.Min(elapsed, 2200));

    internal static bool IsFatalTlsAlert(ReadOnlySpan<byte> data) =>
        data.Length >= 7 && data[0] == 0x15 && data[1] == 0x03 &&
        data[2] is >= 0x01 and <= 0x04 && data[3] == 0x00 && data[4] == 0x02 && data[5] == 0x02;

    internal bool Done { get { lock (_gate) return _streamed; } }
    internal bool IsHandshakeArmed { get { lock (_gate) return _state == HandshakeArmed; } }
    internal bool Waiting { get { lock (_gate) return _state is HandshakeArmed or RequestArmed; } }
    internal bool WaitingForBody { get { lock (_gate) return _state == RequestArmed; } }

    internal bool SilentFastHandshake(long connectMs)
    {
        lock (_gate) return _state == HandshakeArmed && _recvTotal == 0 && connectMs is >= 0 and <= 20;
    }

    // Called only after the normal deadline. Limit additional grace for a
    // responsive TCP route with no incoming TLS bytes. Re-evaluate on every
    // tick so even a single byte restores the usual protection.
    internal int SilentGrace(long connectMs, long elapsed)
    {
        lock (_gate)
        {
            if (_state != HandshakeArmed || _recvTotal != 0 || connectMs is < 0 or > 120)
                return int.MaxValue;
            return connectMs <= 20 ? 0 : (int)Math.Clamp(2200 - elapsed, 0, 2200);
        }
    }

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
            _responseWindow = true;
            _responseBytes = 0;
            _state = RequestArmed;
            return true;
        }
    }

    // Disarm handshake when ServerHello (>= 150 B) arrives, and disarm requests as soon as the server
    // sends a real reply (>= 64 B) so small completed 204/SABR responses never false-timeout.
    internal (bool Disarmed, bool Substantial) Receive(int n, bool incomplete = false)
    {
        if (n <= 0) return (false, false);
        lock (_gate)
        {
            _recvTotal += n;
            bool disarmed = false;
            // A complete short record can be followed by the beginning of a
            // larger record in the next read. Give both packet layouts the same
            // deadline, but never arm on an idle handshake or a proven stream.
            if (incomplete && _state == Idle && _responseWindow && !_streamed)
            {
                _state = RequestArmed;
                _burstRecv = _responseBytes;
            }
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
                if (_burstRecv >= ReplyAckBytes && (!incomplete || _streamed || _burstRecv >= MediaBytes))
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

            bool substantial = false;
            // Certificate chains and multiple tiny replies on a pooled connection
            // are not evidence of one substantial response to an application request.
            if (_responseWindow && (_responseBytes += n) >= MediaBytes)
            {
                _streamed = true;
                _responseWindow = false;
                substantial = true;
            }
            return (disarmed, substantial);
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
        public long? TrialStart;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastStalledHost;
    // One admission across a pair, not one per browser connection. This
    // never resends data or creates a request on the browser's behalf.
    private (string First, long Until)? _retryPair;
    private long _lastGlobalStall;

    internal void Reset()
    {
        lock (_gate)
        {
            _hosts.Clear();
            _retryPair = null;
            _lastStalledHost = null;
            _lastGlobalStall = 0;
        }
    }

    // A terminal failure cannot be retried on this socket. Only the timer needs RetryMs.
    internal bool? Stall(string host, long now, long? started = null, bool trial = false) =>
        Decide(host, now, started, trial: trial).Repeat;

    internal (bool? Repeat, int RetryMs, bool Close) Decide(string host, long now, long? started,
        bool silentFastHandshake = false, bool trial = false)
    {
        lock (_gate)
        {
            // Timestamps are captured before taking the shared lock. An older
            // timer must not delete or overwrite a more recent failure.
            if (now < _lastGlobalStall) return (null, 0, true);
            Prune(now);
            bool knownStalled = _hosts.TryGetValue(host, out var existing) &&
                now >= existing.LastStall && now - existing.LastStall <= RepeatWindowMs;
            // Several already-open sockets to one origin can fail in the same outage.
            // Close a stalled sibling without extending the skip or counting another strike.
            if (existing != null && now < existing.SkipUntil) return (null, 0, true);
            // Protect a healthy different host started right after a stall so fallback playback is never aborted.
            if (!silentFastHandshake && !knownStalled && _lastStalledHost != null && !_lastStalledHost.Equals(host, StringComparison.OrdinalIgnoreCase))
            {
                bool isFallback = started.HasValue
                    ? started.Value >= _lastGlobalStall && started.Value - _lastGlobalStall <= FallbackWindowMs
                    : now >= _lastGlobalStall && now - _lastGlobalStall <= FallbackGraceMs;
                long remaining = FallbackGraceMs - (now - _lastGlobalStall);
                if (isFallback && remaining > 0 && remaining <= FallbackGraceMs)
                    return (null, (int)remaining, false);
            }

            // Never blackhole everything if the user's whole network drops simultaneously.
            int activeOther = _hosts.Count(kv =>
                !kv.Key.Equals(host, StringComparison.OrdinalIgnoreCase) && now < kv.Value.SkipUntil);
            if (activeOther >= MaxActiveSkips) return (null, 0, false);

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
            state.TrialStart = null;
            state.LastStall = now;
            state.SkipUntil = now + (fails == 1 ? FirstSkipMs : RepeatSkipMs);

            // If A was skipped and a subsequent attempt on B also stalled,
            // refusing both immediately can leave the player with no next hop.
            // Simultaneous failures and late replies from older sockets do not count.
            _retryPair = null;
            if (!trial && _lastStalledHost is { } first && !first.Equals(host, StringComparison.OrdinalIgnoreCase)
                && started is { } since && since >= _lastGlobalStall && since <= now
                && _hosts.TryGetValue(first, out var previous) && previous.SkipUntil > now)
                _retryPair = (first, Math.Min(previous.SkipUntil, state.SkipUntil));
            _lastStalledHost = host;
            _lastGlobalStall = now;
            return (fails > 1, 0, true);
        }
    }

    internal bool Skip(string host, long now) => Skip(host, now, out _);

    internal bool Skip(string host, long now, out bool trial)
    {
        lock (_gate)
        {
            trial = false;
            if (!_hosts.TryGetValue(host, out var state) || now >= state.SkipUntil) return false;
            // Chromium can immediately reconnect to the just failed B before
            // the player returns to A. Reserve this one opening for A only.
            if (state.TrialStart.HasValue || _retryPair is not { } pair || now < _lastGlobalStall ||
                now >= pair.Until || !host.Equals(pair.First, StringComparison.OrdinalIgnoreCase)) return true;
            _retryPair = null;
            state.TrialStart = now;
            trial = true;
            return false;
        }
    }

    internal bool Success(string host, long started, long now, long? trialStart = null)
    {
        lock (_gate)
        {
            if (now < _lastGlobalStall || started > now) return false;
            bool trialRecovered = _hosts.TryGetValue(host, out var state) &&
                state.TrialStart is { } trial && trialStart == trial && started >= trial;
            if (state != null && ((now >= state.SkipUntil && started >= state.LastStall) || trialRecovered))
                _hosts.Remove(host);
            if (started >= _lastGlobalStall) _retryPair = null;
            if (trialRecovered && string.Equals(host, _lastStalledHost, StringComparison.OrdinalIgnoreCase))
                _lastStalledHost = null;

            // Once a fallback host delivers real media, clear fallback protection immediately
            // so the next video on another stalling server is never locked out.
            if (_lastStalledHost != null &&
                !_lastStalledHost.Equals(host, StringComparison.OrdinalIgnoreCase) &&
                started >= _lastGlobalStall)
            {
                _lastStalledHost = null;
                return now >= _lastGlobalStall && now - _lastGlobalStall <= 10000;
            }
            return false;
        }
    }

    private void Prune(long now)
    {
        if (_hosts.Count == 0) return;
        List<string>? expired = null;
        foreach (var (key, state) in _hosts)
        {
            if (now - state.LastStall > EntryTtlMs)
                (expired ??= []).Add(key);
        }
        if (expired != null)
            foreach (var key in expired) _hosts.Remove(key);
    }
}
