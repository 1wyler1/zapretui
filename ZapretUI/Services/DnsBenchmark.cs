using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace ZapretUI.Services;

// One connection pool per provider. Never consult another DNS server to find
// the endpoint under test, even for a template using a TLS hostname.
internal sealed class DnsProbeClient : IDisposable
{
    private readonly DnsProvider? _provider;
    private readonly IPAddress? _address;
    private readonly HttpClient? _client;

    internal DnsProbeClient(DnsProvider? provider, bool encrypted, HttpMessageHandler? handler = null)
    {
        _provider = provider;
        if (provider == null) return;
        _address = IPAddress.Parse(provider.Address(encrypted));
        if (!provider.UseHttps(encrypted)) return;
        _client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            MaxConnectionsPerServer = 2,
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(_address, 443, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket:true);
                }
                catch { socket.Dispose(); throw; }
            }
        })
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            MaxResponseContentBufferSize = 8192
        };
        _client.DefaultRequestHeaders.Accept.ParseAdd("application/dns-message");
    }

    internal async Task<IPAddress[]> QueryAsync(string host, CancellationToken ct)
    {
        try
        {
            if (_provider == null)
                return await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
            if (_client == null)
                return await ProbeDns.QueryUdpAsync(host, _address!, ct, strict:true).ConfigureAwait(false);
            byte[] query = ProbeDns.BuildDnsQuery(host, 0);
            string encoded = Convert.ToBase64String(query).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            using var response = await _client.GetAsync(_provider.Template + "?dns=" + encoded, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentType?.MediaType != "application/dns-message") return [];
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return ProbeDns.ParseCheckedAnswer(bytes, query, 0);
        }
        catch (Exception e) when (e is HttpRequestException or SocketException or OperationCanceledException) { return []; }
    }

    public void Dispose() => _client?.Dispose();
}

internal sealed record DnsScore(DnsProvider? Provider, int Replies, int Covered, int MedianMs, int TailMs,
    bool Suspicious, string[] Missed)
{
    internal bool Eligible => Provider != null && !Suspicious &&
        Covered == DnsBenchmark.Hosts.Count && Replies == DnsBenchmark.Attempts;
}

// A test can recommend a server, but never replace an explicit choice.
internal sealed class DnsSelection
{
    internal DnsProvider? Input { get; private set; }
    internal DnsProvider? Manual { get; private set; }
    private bool _fromInput;

    internal void Edit(string text, bool encrypted)
    {
        string value = text.Trim();
        Input = DnsCatalog.All.FirstOrDefault(p => p.Address(encrypted) == value) ?? DnsCatalog.Custom(value);
        if (_fromInput) Manual = Input;
    }

    internal void Pick(DnsProvider provider, bool fromInput)
    {
        if (fromInput ? provider != Input : !DnsCatalog.All.Contains(provider)) return;
        Manual = provider;
        _fromInput = fromInput;
    }

    internal void Reset()
    {
        Manual = null;
        _fromInput = false;
    }

    internal DnsProvider? Current(DnsScore? recommendation) => Manual ??
        (!_fromInput && recommendation is { Eligible: true } ? recommendation.Provider : null);

    internal static bool CanApply(DnsState state, DnsProvider? active, DnsProvider? selected) =>
        selected != null && state switch
        {
            DnsState.Active => active != null && active != selected,
            DnsState.RestorePending or DnsState.PreviousAdapter or DnsState.Unsupported => false,
            _ => true
        };
}

internal static class DnsBenchmark
{
    internal static IReadOnlyList<string> Hosts { get; } = Array.AsReadOnly(
        StrategyTester.TransferTargets.Select(t => new Uri(t.Url).Host).Append("googlevideo.com").Distinct().ToArray());
    internal static int Attempts => Hosts.Count * 2;

    internal static DnsScore? Best(IEnumerable<DnsScore> scores) => scores
        .Where(s => s.Eligible).OrderByDescending(s => s.Replies)
        .ThenBy(s => 3L*s.MedianMs + s.TailMs)
        .ThenBy(s => s.Provider!.Id, StringComparer.Ordinal).FirstOrDefault();

    internal static async Task<DnsScore> MeasureAsync(DnsProvider? provider, bool encrypted,
        CancellationToken token, Func<string, CancellationToken, Task<IPAddress[]>>? query = null)
    {
        using var client = new DnsProbeClient(provider, encrypted);
        query ??= client.QueryAsync;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(8000);
        var replies = new List<(string Host, int Ms, IPAddress[] Ips)>();
        var missed = new List<string>();
        bool suspicious = false;

        async Task<(string Host,int Ms,IPAddress[] Ips)> Probe(string host)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            timeout.CancelAfter(1700);
            long start = Stopwatch.GetTimestamp();
            try
            {
                var ips = await query(host, timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                return (host, Math.Max(1, (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds), ips);
            }
            catch (Exception e) when (e is SocketException or HttpRequestException or OperationCanceledException)
            {
                return (host, 0, []);
            }
        }

        // Limit simultaneous requests, and keep the two passes separate.
        for (int round = 0; round < 2; round++)
        {
            foreach (var pair in Hosts.Chunk(2))
            {
                token.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested) { missed.AddRange(pair); continue; }
                var samples = await Task.WhenAll(pair.Select(Probe)).ConfigureAwait(false);
                foreach (var sample in samples)
                {
                    if (sample.Ips.Any(StrategyTester.IsSyntheticAddress)) suspicious = true;
                    if (sample.Ips.Length == 0 || !sample.Ips.All(DnsCheck.Valid)) missed.Add(sample.Host);
                    else replies.Add(sample);
                }
            }
        }
        token.ThrowIfCancellationRequested();
        // A common block page can return the same public IPv4 for unrelated services.
        if (replies.Select(r => r.Host).Distinct().Count() >= 4 &&
            replies.SelectMany(r => r.Ips).Distinct().Count() == 1) suspicious = true;
        var times = replies.Select(r => r.Ms).Order().ToArray();
        int n = times.Length;
        return new(provider, n, replies.Select(r => r.Host).Distinct().Count(),
            n == 0 ? 0 : (times[(n-1)/2] + times[n/2])/2,
            n == 0 ? 0 : times[(n*9-1)/10], suspicious, [..missed.Distinct()]);
    }
}
