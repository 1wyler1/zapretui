using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ZapretUI.Services;

// Fallback DNS for strategy and transfer probes when the system resolver returns
// a spoofed NXDOMAIN (e.g. ISP UDP:53 filtering on 1.1.1.1 / 8.8.8.8 for YouTube).
// Only public IPs are accepted; TLS certificate validation still runs on the real hostname.
internal static class ProbeDns
{
    private const long CacheTtlMs = 90_000;
    private static readonly IPAddress[] StaticUdpServers =
    [
        IPAddress.Parse("1.0.0.1"),
        IPAddress.Parse("9.9.9.9"),
        IPAddress.Parse("77.88.8.8")
    ];
    private static readonly string[] DohTemplates =
    [
        "https://dns.google/resolve?name={0}&type=A",
        "https://cloudflare-dns.com/dns-query?name={0}&type=A",
        "https://dns.quad9.net:5053/dns-query?name={0}&type=A"
    ];
    // Each lookup keeps its original generation. A late reply after an adapter
    // or DNS change can only write into the old, disconnected dictionary.
    internal sealed class Generation
    {
        internal readonly ConcurrentDictionary<string, (IPAddress[] Ips, long ExpiresAt)> Fallback =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private static Generation _current = new();
    internal static Generation Current => Volatile.Read(ref _current);
    internal static void ClearCache() => Volatile.Write(ref _current, new Generation());

    internal static async Task<(IPAddress[] Addresses, bool UsedFallback)> ResolveWithStatusAsync(
        string host, CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>>? osResolve = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? fallbackResolve = null,
        Generation? generation = null)
    {
        if (!ValidHost(host)) throw new SocketException((int)SocketError.HostNotFound);

        var cache = (generation ?? Current).Fallback;
        long now = Environment.TickCount64;
        if (cache.TryGetValue(host, out var cached) && now < cached.ExpiresAt)
            return (cached.Ips, true);

        osResolve ??= static (h, token) => Dns.GetHostAddressesAsync(h, token);
        Exception? osFailure = null;
        try
        {
            var ips = await osResolve(host, ct).ConfigureAwait(false);
            if (ips.Length > 0 && !AllSinkhole(ips))
                return (ips, false);
        }
        catch (SocketException ex)
        {
            osFailure = ex;
        }

        ct.ThrowIfCancellationRequested();
        var fallback = await (fallbackResolve ?? ResolveFallbackAsync)(host, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (fallback.Length > 0)
        {
            cache[host] = (fallback, Environment.TickCount64 + CacheTtlMs);
            return (fallback, true);
        }

        if (osFailure != null) throw osFailure;
        throw new SocketException((int)SocketError.HostNotFound);
    }

    internal static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        (await ResolveWithStatusAsync(host, ct).ConfigureAwait(false)).Addresses;

    internal static bool ValidHost(string host) =>
        host is { Length: > 0 and <= 253 } &&
        !host.StartsWith('.') && !host.EndsWith('.') && !host.Contains("..", StringComparison.Ordinal) &&
        host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');

    internal static bool AllSinkhole(IPAddress[] ips) =>
        ips.Length > 0 && ips.All(ip => ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any));

    private static async Task<IPAddress[]> ResolveFallbackAsync(string host, CancellationToken ct)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        race.CancelAfter(2500);
        var token = race.Token;

        var tasks = new List<Task<IPAddress[]>>();
        foreach (var server in CollectUdpServers())
            tasks.Add(QueryUdpAsync(host, server, token, strict: true));
        foreach (var template in DohTemplates)
            tasks.Add(QueryDohAsync(string.Format(template, host), token));

        try
        {
            while (tasks.Count > 0)
            {
                var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
                tasks.Remove(finished);
                try
                {
                    var ips = await finished.ConfigureAwait(false);
                    if (ips.Length > 0)
                    {
                        race.Cancel();
                        return ips;
                    }
                }
                catch { }
            }
        }
        finally
        {
            race.Cancel();
        }
        return [];
    }

    private static IPAddress[] CollectUdpServers()
    {
        var seen = new HashSet<IPAddress>();
        var result = new List<IPAddress>();
        void Add(IPAddress ip)
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork) return;
            // Skip 1.1.1.1 and 8.8.8.8 — commonly poisoned on UDP:53 by ISPs.
            var b = ip.GetAddressBytes();
            if (b is [1, 1, 1, 1] or [8, 8, 8, 8] or [127, ..] or [0, ..]) return;
            if (seen.Add(ip)) result.Add(ip);
        }

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                if (props.GatewayAddresses.Count == 0) continue;
                foreach (var gw in props.GatewayAddresses) Add(gw.Address);
                foreach (var dns in props.DnsAddresses) Add(dns);
            }
        }
        catch { }

        foreach (var ip in StaticUdpServers) Add(ip);
        return [.. result];
    }

    internal static async Task<IPAddress[]> QueryUdpAsync(string host, IPAddress server, CancellationToken ct, bool strict = false)
    {
        try
        {
            ushort txId = (ushort)RandomNumberGenerator.GetInt32(0, 65536);
            byte[] query = BuildDnsQuery(host, txId);
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Connect(server, 53);
            await udp.SendAsync(query, ct).ConfigureAwait(false);
            var reply = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            return strict ? ParseCheckedAnswer(reply.Buffer, query, txId) : ParseDnsARecords(reply.Buffer, txId);
        }
        catch { return []; }
    }

    private static async Task<IPAddress[]> QueryDohAsync(string url, CancellationToken ct)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(2),
                PooledConnectionLifetime = TimeSpan.Zero
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(2.5),
                MaxResponseContentBufferSize = 32768
            };
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "application/dns-json");
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return [];
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseDohJson(json);
        }
        catch { return []; }
    }

    internal static byte[] BuildDnsQuery(string host, ushort txId)
    {
        using var ms = new MemoryStream(64);
        ms.WriteByte((byte)(txId >> 8));
        ms.WriteByte((byte)(txId & 0xFF));
        // Flags: RD=1 (0x0100), QDCOUNT=1, AN/NS/AR=0
        ms.Write([0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        foreach (var label in host.Split('.'))
        {
            byte[] bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63) throw new ArgumentException("Invalid DNS label");
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0);
        ms.Write([0x00, 0x01, 0x00, 0x01]); // QTYPE=A, QCLASS=IN
        return ms.ToArray();
    }

    // Direct comparison must not accept a truncated reply, a different question,
    // or an answer containing a private or synthetic address.
    internal static IPAddress[] ParseCheckedAnswer(byte[] msg, byte[] query, ushort expectedTxId)
    {
        if (query.Length < 17 || msg.Length < query.Length || (msg[2] & 0xFA) != 0x80 ||
            (msg[3] & 0x0F) != 0 || ((msg[0] << 8) | msg[1]) != expectedTxId ||
            msg[4] != 0 || msg[5] != 1 || !msg.AsSpan(12, query.Length - 12).SequenceEqual(query.AsSpan(12)))
            return [];
        int q = 12;
        string? host = ReadName(msg, ref q);
        if (host == null || q != query.Length - 4) return [];
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var records = new List<(string Owner, IPAddress Address)>();
        int off = query.Length;
        int answers = (msg[6] << 8) | msg[7];
        if (answers is 0 or > 128) return [];
        for (int i = 0; i < answers; i++)
        {
            var owner = ReadName(msg, ref off);
            if (owner == null || off + 10 > msg.Length) return [];
            int type = (msg[off] << 8) | msg[off + 1];
            int cls = (msg[off + 2] << 8) | msg[off + 3];
            int len = (msg[off + 8] << 8) | msg[off + 9];
            off += 10;
            if (off + len > msg.Length || cls != 1) return [];
            if (type == 1)
            {
                if (len != 4) return [];
                var ip = new IPAddress(msg.AsSpan(off, 4));
                if (!VideoRelay.PublicAddress(ip)) return [];
                records.Add((owner, ip));
            }
            else if (type == 5)
            {
                int next = off;
                string? target = ReadName(msg, ref next);
                if (target == null || next != off + len || !aliases.TryAdd(owner, target)) return [];
            }
            off += len;
        }
        for (int n = 0; aliases.TryGetValue(host, out var next); n++)
        {
            if (n >= aliases.Count) return [];
            host = next;
        }
        if (records.Any(r => !host.Equals(r.Owner, StringComparison.OrdinalIgnoreCase))) return [];
        return records.Select(r => r.Address).Distinct().ToArray();
    }

    private static string? ReadName(byte[] data, ref int offset)
    {
        int pos = offset, end = -1;
        var name = new StringBuilder();
        for (int steps = 0; steps < 128 && pos < data.Length; steps++)
        {
            int size = data[pos++];
            if (size == 0)
            {
                offset = end < 0 ? pos : end;
                return name.Length > 0 ? name.ToString() : null;
            }
            if ((size & 0xC0) == 0xC0)
            {
                if (pos >= data.Length) return null;
                int pointer = ((size & 0x3F) << 8) | data[pos++];
                if (pointer < 12 || pointer >= pos - 2) return null;
                if (end < 0) end = pos;
                pos = pointer;
                continue;
            }
            if (size > 63 || pos + size > data.Length) return null;
            if (name.Length != 0) name.Append('.');
            for (int n = 0; n < size; n++)
            {
                char c = (char)data[pos++];
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) return null;
                name.Append(c);
            }
            if (name.Length > 253) return null;
        }
        return null;
    }

    internal static IPAddress[] ParseDnsARecords(byte[] msg, ushort expectedTxId)
    {
        if (msg.Length < 12) return [];
        ushort txId = (ushort)((msg[0] << 8) | msg[1]);
        if (txId != expectedTxId) return [];
        bool isResponse = (msg[2] & 0x80) != 0;
        int rcode = msg[3] & 0x0F;
        if (!isResponse || rcode != 0) return [];

        int qd = (msg[4] << 8) | msg[5];
        int an = (msg[6] << 8) | msg[7];
        int off = 12;
        for (int i = 0; i < qd; i++)
        {
            off = SkipDnsName(msg, off);
            if (off < 0 || off + 4 > msg.Length) return [];
            off += 4;
        }

        var ips = new List<IPAddress>();
        for (int i = 0; i < an && off < msg.Length; i++)
        {
            off = SkipDnsName(msg, off);
            if (off < 0 || off + 10 > msg.Length) break;
            int type = (msg[off] << 8) | msg[off + 1];
            int cls = (msg[off + 2] << 8) | msg[off + 3];
            int rdlen = (msg[off + 8] << 8) | msg[off + 9];
            off += 10;
            if (off + rdlen > msg.Length) break;
            if (type == 1 && cls == 1 && rdlen == 4)
            {
                var ip = new IPAddress(msg.AsSpan(off, 4));
                if (VideoRelay.PublicAddress(ip) && !ips.Contains(ip)) ips.Add(ip);
            }
            off += rdlen;
        }
        return [.. ips];
    }

    private static int SkipDnsName(byte[] msg, int off)
    {
        int jumps = 0;
        while (off < msg.Length)
        {
            byte len = msg[off];
            if (len == 0) return off + 1;
            if ((len & 0xC0) == 0xC0) return off + 2 <= msg.Length ? off + 2 : -1;
            if ((len & 0xC0) != 0 || ++jumps > 64) return -1;
            off += 1 + len;
        }
        return -1;
    }

    internal static IPAddress[] ParseDohJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("Status", out var st) || st.GetInt32() != 0) return [];
            if (!root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array) return [];
            var ips = new List<IPAddress>();
            foreach (var item in answers.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var t) || t.GetInt32() != 1) continue;
                if (!item.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.String) continue;
                if (IPAddress.TryParse(d.GetString(), out var ip) &&
                    ip.AddressFamily == AddressFamily.InterNetwork &&
                    VideoRelay.PublicAddress(ip) && !ips.Contains(ip))
                    ips.Add(ip);
            }
            return [.. ips];
        }
        catch { return []; }
    }
}

// Scope in-flight requests to one relay session. Only ProbeDns owns a result
// cache. A caller abandoning its CONNECT must not cancel another caller's DNS.
internal sealed class VideoDns
{
    private const int SystemBudgetMs = 900;
    private readonly CancellationToken _sessionStop;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _osResolve;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? _fallbackResolve;
    private readonly int _timeoutMs;
    private readonly Dictionary<string, Lazy<Task<IPAddress[]>>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private ProbeDns.Generation? _generation;
    private long _shared;

    internal VideoDns(CancellationToken sessionStop) : this(sessionStop, null, null) { }

    internal VideoDns(CancellationToken sessionStop,
        Func<string, CancellationToken, Task<IPAddress[]>>? osResolve,
        Func<string, CancellationToken, Task<IPAddress[]>>? fallbackResolve,
        int timeoutMs = 3500)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);
        _sessionStop = sessionStop;
        _osResolve = osResolve ?? ((host, token) => Dns.GetHostAddressesAsync(host, token));
        _fallbackResolve = fallbackResolve;
        _timeoutMs = timeoutMs;
    }

    internal long SharedCount => Interlocked.Read(ref _shared);

    internal async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _sessionStop.ThrowIfCancellationRequested();
        if (!ProbeDns.ValidHost(host)) throw new SocketException((int)SocketError.HostNotFound);

        Lazy<Task<IPAddress[]>> lookup;
        lock (_pending)
        {
            var generation = ProbeDns.Current;
            if (!ReferenceEquals(generation, _generation))
            {
                _pending.Clear();
                _generation = generation;
            }
            if (_pending.TryGetValue(host, out var existing))
            {
                lookup = existing;
                Interlocked.Increment(ref _shared);
            }
            else
            {
                lookup = new(() => LookupAsync(host, generation));
                _pending.Add(host, lookup);
            }
        }
        return await WaitAsync(lookup.Value, ct).ConfigureAwait(false);
    }

    private async Task<IPAddress[]> LookupAsync(string host, ProbeDns.Generation generation)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_sessionStop);
            deadline.CancelAfter(_timeoutMs);
            var token = deadline.Token;
            token.ThrowIfCancellationRequested();
            var query = ProbeDns.ResolveWithStatusAsync(host, token, ResolveSystemAsync, _fallbackResolve, generation);
            var answer = await WaitAsync(query, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return answer.Addresses;
        }
        finally
        {
            lock (_pending)
                if (ReferenceEquals(generation, _generation)) _pending.Remove(host);
        }
    }

    // Reserve time for the existing fallback race within the shared lookup deadline.
    // Treat only the native timer as a DNS timeout. Session cancellation must propagate.
    private async Task<IPAddress[]> ResolveSystemAsync(string host, CancellationToken ct)
    {
        if (_timeoutMs <= SystemBudgetMs)
            return await _osResolve(host, ct).ConfigureAwait(false);

        using var native = CancellationTokenSource.CreateLinkedTokenSource(ct);
        native.CancelAfter(SystemBudgetMs);
        try
        {
            return await WaitAsync(_osResolve(host, native.Token), native.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (native.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new SocketException((int)SocketError.TimedOut);
        }
    }

    // Bound the wait even if a resolver ignores cancellation. Observe a late
    // exception when the last caller has already left.
    private static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken ct)
    {
        try { return await task.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ = task.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }
}
