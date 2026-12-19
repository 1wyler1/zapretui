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
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(48);
    private readonly Action<string> _log;
    private readonly VideoHealth _health = new();
    internal int Port { get; }

    internal VideoRelay(Action<string> log)
    {
        _log = log;
        _listener.ExclusiveAddressUse = true;
        try { _listener.Start(32); }
        catch { _listener.Dispose(); _stop.Dispose(); throw; }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = ListenAsync(_stop.Token);
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var socket = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || !_slots.Wait(0, CancellationToken.None)) socket.Dispose();
                else _ = HandleAsync(socket, ct);
            }
            catch (Exception) when (ct.IsCancellationRequested) { break; }
            catch (SocketException)
            {
                try { await Task.Delay(150, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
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

    private async Task HandleAsync(TcpClient client, CancellationToken stop)
    {
        using (client)
        using (var upstream = new TcpClient())
        using (var life = CancellationTokenSource.CreateLinkedTokenSource(stop))
        try
        {
            life.CancelAfter(5000);
            var ct = life.Token;
            client.NoDelay = true;
            var browser = client.GetStream();
            var header = new byte[8192];
            int count = 0, split;
            do
            {
                if (count == header.Length) return;
                int n = await browser.ReadAsync(header.AsMemory(count), ct).ConfigureAwait(false);
                if (n == 0) return;
                count += n;
                split = header.AsSpan(0,count).IndexOf("\r\n\r\n"u8);
            } while (split < 0);
            int lineEnd = header.AsSpan(0, split + 2).IndexOf("\r\n"u8);
            string? host = Destination(Encoding.ASCII.GetString(header, 0, lineEnd));
            if (host == null || _health.Skip(host, Environment.TickCount64))
            {
                await browser.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray(),ct).ConfigureAwait(false);
                return;
            }

            var addresses = await Dns.GetHostAddressesAsync(host,ct).ConfigureAwait(false);
            var usable = addresses.Where(PublicAddress).OrderBy(ip=>ip.AddressFamily != AddressFamily.InterNetwork).ToArray();
            if (usable.Length == 0) return;
            long start = Environment.TickCount64;
            await upstream.ConnectAsync(usable,443,ct).ConfigureAwait(false);
            // Allow extra time for slow TCP or TLS handshakes.
            long connectMs = Environment.TickCount64 - start;
            upstream.NoDelay = true;
            var server = upstream.GetStream();
            await browser.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(),ct).ConfigureAwait(false);
            if (count > split+4) await server.WriteAsync(header.AsMemory(split+4,count-split-4),ct).ConfigureAwait(false);
            life.CancelAfter(TimeSpan.FromSeconds(60));
            var watch = new VideoStart();
            long firstReplyMs = -1;
            using var timer = new CancellationTokenSource();
            using var registration = timer.Token.Register(() =>
            {
                if (ct.IsCancellationRequested || !watch.Expire()) return;
                bool? pause = _health.Stall(host, Environment.TickCount64, start);
                if (pause == null || watch.Done) return;
                life.Cancel();
                _log(pause.Value ? UiText.Get("[YT] Повторная задержка. Пропускаю ") + host + UiText.Get(" до 12 с.")
                           : UiText.Get("[YT] Нет данных в начале загрузки. Повторный выбор сервера · ") + host);
            });
            async Task Copy(NetworkStream from, NetworkStream to, bool incoming)
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent(32768);
                try
                {
                    while (true)
                    {
                        int n = await from.ReadAsync(buf.AsMemory(),ct).ConfigureAwait(false);
                        if (n == 0) return;
                        if (!watch.Done)
                        {
                            if (incoming && Volatile.Read(ref firstReplyMs) < 0)
                                Volatile.Write(ref firstReplyMs, Environment.TickCount64 - start);
                            if (incoming && watch.Receive(n))
                            {
                                life.CancelAfter(Timeout.Infinite);
                                timer.CancelAfter(Timeout.Infinite);
                                _health.Success(host, start, Environment.TickCount64);
                            }
                            if (!incoming && watch.Send(n))
                            {
                                int deadline = VideoStart.Budget(connectMs, Volatile.Read(ref firstReplyMs));
                                timer.CancelAfter(deadline);
                            }
                        }
                        await to.WriteAsync(buf.AsMemory(0,n),ct).ConfigureAwait(false);
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buf, clearArray:true); }
            }
            var up = Copy(browser,server,false);
            var down = Copy(server,browser,true);
            await Task.WhenAny(up,down).ConfigureAwait(false);
            life.Cancel();
            await Task.WhenAll(up,down).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally { _slots.Release(); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}

// Infer a substantial encrypted request after the first server reply. Never time a
// preconnect, ordinary TLS handshake or a stream that already delivered media.
internal sealed class VideoStart
{
    // A one-shot timeout is not proof of completed startup. If the alternate
    // connection is protected, Receive must still disarm its 60 s lifetime.
    private const int Waiting=0, Armed=1, Streaming=2, TimedOut=3;
    private int _received, _sent, _state;
    internal static int Budget(long connectMs, long firstReplyMs) =>
        firstReplyMs < 0 ? 3000 :
        (int)Math.Clamp(700L + 4 * Math.Max(connectMs, firstReplyMs), 1000L, 5000L);
    internal bool Done => Volatile.Read(ref _state) == Streaming;
    internal bool Send(int n) => Volatile.Read(ref _received)>0 && (_sent += n) >= 1600
        && Interlocked.CompareExchange(ref _state, Armed, Waiting) == Waiting;
    internal bool Receive(int n) => Interlocked.Add(ref _received,n)>=12288 && Interlocked.Exchange(ref _state, Streaming) != Streaming;
    internal bool Expire() => Interlocked.CompareExchange(ref _state, TimedOut, Armed) == Armed;
}

// One temporary exclusion at a time, bounded retries. A new strategy session starts clean.
internal sealed class VideoHealth
{
    private readonly object _gate = new();
    private string? _candidate;
    private long _protectUntil, _skipUntil;
    private int _remaining;
    private bool _confirmed, _learned;
    private long _lastStall;

    // null means the server must not be put into cooldown.
    internal bool? Stall(string host, long now, long? started = null)
    {
        lock (_gate)
        {
            // Check the connection start and commit the decision under one lock.
            // A retry started during protection must stay safe even if its timer fires later.
            if (_candidate != null && _candidate != host && started < _protectUntil) return null;
            if (_candidate != null && now < _protectUntil)
            {
                if (_candidate != host || _confirmed) return null;
                _lastStall = now;
                _confirmed = true;
                _remaining = 2;
                _protectUntil = _skipUntil = now + 12000;
                return true;
            }
            _candidate = host;
            _lastStall = now;
            _confirmed = _learned = false;
            _protectUntil = now + 30000;
            _remaining = 1;
            _skipUntil = now + 1000;
            return false;
        }
    }

    internal bool Skip(string host, long now)
    {
        lock (_gate)
        {
            if (_candidate != host || now >= _skipUntil || _remaining <= 0) return false;
            _remaining--;
            return true;
        }
    }

    internal void Success(string host, long started, long now)
    {
        lock (_gate)
        {
            if (_candidate == host)
            {
                _candidate = null;
                return;
            }
            // Only a new connection just after this stall can serve as evidence.
            // Never prolong the same cooldown in response to background traffic.
            if (_candidate == null || _learned || started < _lastStall ||
                started - _lastStall > 2500 || now - _lastStall > 6000) return;
            _learned = true;
            // A working alternate ends the global hold after a short grace period.
            // Avoid penalising unrelated videos on the next server.
            _protectUntil = Math.Min(_protectUntil, now + 3500);
            if (!_confirmed)
            {
                _remaining = 1;
                _skipUntil = now + 3500;
            }
        }
    }
}

