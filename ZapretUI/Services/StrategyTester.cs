using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace ZapretUI.Services;

public sealed record ProbeTarget(string ShortName, string Url);

public sealed record ProbeResult(string ShortName, bool Success, int LatencyMs, string? Error = null, bool Unstable = false, bool TwoOfThree = false)
{
    public bool ThreeSucceeded { get; init; }
    // All replies with a latency spike still beat a missing reply.
    public int StabilityRank => !Unstable ? 0 : ThreeSucceeded ? 1 : TwoOfThree ? 2 : 3;
}

public sealed record StrategyTestResult(
    StrategyItem Strategy,
    bool EngineCrashed,
    List<ProbeResult> Probes,
    string? ErrorReason = null, string Diagnostic = "")
{
    public int PassedCount => Probes.Count(p => p.Success);
    public int StableCount => Probes.Count(p => p.Success && !p.Unstable);
    public bool HasMainService => Probes.Any(p => p.Success && p.ShortName is not ("YT-Img" or "DC-CDN"));
    public int TotalCount => Probes.Count;
    public int AvgLatencyMs => PassedCount > 0
        ? (int)Probes.Where(p => p.Success).Average(p => p.LatencyMs)
        : int.MaxValue;
}

public sealed class StrategyTester
{
    private Action<string>? _log;

    private static readonly ProbeTarget[] Targets =
    [
        new("YT", "https://www.youtube.com/"),
        new("YT-Img", "https://i.ytimg.com/vi/dQw4w9WgXcQ/default.jpg"),
        new("Discord", "https://discord.com/api/v10/gateway"),
        new("DC-CDN", "https://cdn.discordapp.com/embed/avatars/0.png"),
        new("X", "https://x.com/")
    ];

    public static int TargetCount => Targets.Length;

    internal static bool IsSyntheticAddress(IPAddress address) =>
        (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).GetAddressBytes() is [198, 18 or 19, _, _];

    public async Task WarmUpDnsAsync(Action<string>? log, CancellationToken ct)
    {
        _log = log;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        int syntheticHosts = 0;
        var hosts = Targets.Select(t => new Uri(t.Url).Host).Distinct();

        await Task.WhenAll(hosts.Select(WarmAsync));
        ct.ThrowIfCancellationRequested();
        if (syntheticHosts >= 2)
            log?.Invoke(UiText.Get("[DNS] Несколько сайтов получили служебные адреса. VPN может влиять на результаты. Для проверки сети провайдера отключите внешний VPN и повторите тест."));

        async Task WarmAsync(string host)
        {
            try
            {
                var ips = await Dns.GetHostAddressesAsync(host, deadline.Token).ConfigureAwait(false);
                if (ips.Length > 0 && ips.All(IsSyntheticAddress)) Interlocked.Increment(ref syntheticHosts);
                if (host == "i.ytimg.com")
                {
                    string ipList = string.Join(", ", ips.Take(3).Select(x => x.ToString()));
                    log?.Invoke($"[{DateTime.Now:HH:mm:ss}] [DNS] {host} -> {ipList}");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (host == "i.ytimg.com")
                    log?.Invoke(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [DNS] Не удалось получить адрес для {host}"));
            }
        }
    }

    public async Task<StrategyTestResult> TestStrategyAsync(
        ZapretRunner runner,
        StrategyItem strategy,
        bool gameFilter,
        bool telegramBypass,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!await runner.StartForTestAsync(strategy.Args, gameFilter, telegramBypass, ct).ConfigureAwait(false))
        {
            return new StrategyTestResult(
                strategy,
                EngineCrashed: true,
                Targets.Select(t => new ProbeResult(t.ShortName, false, 0)).ToList(),
                runner.LastError);
        }

        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            MaxResponseDrainSize = 0,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            MaxConnectionsPerServer = 2,
            // Use the system address order, including IPv6 where available.
            AutomaticDecompression = DecompressionMethods.All
        };

        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

        var tasks = Targets.Select(target => strategy.ShortCode == "S1"
            ? ConfirmStableAsync(client, target, ct) : ProbeTwiceAsync(client, target, ct)).ToArray();
        var results = await Task.WhenAll(tasks);
        string diagnostic = "";
        if (strategy.ShortCode == "D1" && runner.IsRunning)
        {
            var image = Targets.Single(t => t.ShortName == "YT-Img");
            if (results.Any(p => p.ShortName == image.ShortName && p.Error?.StartsWith("HTTP 429", StringComparison.Ordinal) == true))
                diagnostic = UiText.Get("Диагностика IP отложена из-за ограничения запросов");
            else
            {
                var families = await Task.WhenAll(ProbeFamilyAsync(image, AddressFamily.InterNetwork, ct),
                    ProbeFamilyAsync(image, AddressFamily.InterNetworkV6, ct));
                diagnostic = FamilySummary(families[0], families[1]);
                _log?.Invoke($"[D1] {image.ShortName} · {diagnostic} · {families[0].Error} {families[1].Error}".Trim());
            }
        }

        ct.ThrowIfCancellationRequested();
        var details = results.Select(r => r.Success
            ? UiText.Format($"{r.ShortName} {r.LatencyMs} мс") +
              (r.ThreeSucceeded ? " (3/3)" : r.TwoOfThree ? " (2/3)" : r.Unstable ? " (1/2)" : " (2/2)") +
              (r.Unstable ? $" · {r.Error}" : "")
            : $"{r.ShortName} — {r.Error}");
        _log?.Invoke($"[{DateTime.Now:HH:mm:ss}] [HTTPS] {strategy.ShortCode} · {string.Join(" · ", details)}");
        if (!runner.IsRunning)
            return new StrategyTestResult(strategy, true, [.. results], runner.LastError);
        return new StrategyTestResult(strategy, EngineCrashed: false, [.. results], Diagnostic: diagnostic);
    }

    // Diagnostics are informational only. A single-stack ISP must not lose a point.
    internal static string FamilySummary(ProbeResult v4, ProbeResult v6)
    {
        static string Status(ProbeResult r) => r.Success ? UiText.Format($"{r.LatencyMs} мс") : UiText.Get("нет ответа");
        return UiText.Format($"Превью YT  ·  IPv4 — {Status(v4)}  ·  IPv6 — {Status(v6)}");
    }

    private static async Task<ProbeResult> ProbeFamilyAsync(ProbeTarget target, AddressFamily family, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            UseCookies = false, UseProxy = false, AllowAutoRedirect = false, MaxResponseDrainSize = 0,
            ConnectCallback = async (context, token) =>
            {
                var endpoint = context.DnsEndPoint;
                var ips = await Dns.GetHostAddressesAsync(endpoint.Host, family, token).ConfigureAwait(false);
                if (ips.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
                var socket = new Socket(family, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(ips, endpoint.Port, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        using var client = new HttpClient(handler);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return await ProbeTargetAsync(client, target, 2500, ct).ConfigureAwait(false);
    }

    internal static Task<ProbeResult> ConfirmStableAsync(HttpClient client, ProbeTarget target, CancellationToken ct) =>
        MeasureAsync(client, target, ct, confirm: true);

    internal static Task<ProbeResult> ProbeTwiceAsync(HttpClient client, ProbeTarget target, CancellationToken ct) =>
        MeasureAsync(client, target, ct, confirm: false);

    // Require both an absolute and a relative difference to ignore ordinary jitter.
    internal static bool LargeSpread(int a, int b) =>
        Math.Abs(a - b) >= 100 && Math.Max(a, b) >= 2L * Math.Min(a, b);

    internal static ProbeResult Aggregate(ProbeResult first, ProbeResult second, ProbeResult? third = null)
    {
        if (!first.Success && !second.Success) return second;
        if (!first.Success || !second.Success)
            return (first.Success ? first : second) with { Unstable = true, Error = first.Error ?? second.Error };

        int a = first.LatencyMs, b = second.LatencyMs;
        var pair = first with { LatencyMs = (a + b + 1) / 2 };
        if (third == null) return pair;
        if (!third.Success) return pair with { Unstable = true, Error = third.Error, TwoOfThree = true };

        int c = third.LatencyMs;
        int low = Math.Min(Math.Min(a, b), c), high = Math.Max(Math.Max(a, b), c);
        bool spike = LargeSpread(low, high);
        return first with
        {
            LatencyMs = a + b + c - low - high,
            ThreeSucceeded = true,
            Unstable = spike,
            Error = spike ? UiText.Format($"Разброс отклика от {low} до {high} мс") : null
        };
    }

    private static async Task<ProbeResult> MeasureAsync(HttpClient client, ProbeTarget target, CancellationToken ct, bool confirm)
    {
        var clock = Stopwatch.StartNew();
        var first = await ProbeTargetAsync(client, target, 3500, ct).ConfigureAwait(false);
        if (first.Error?.StartsWith("HTTP 429", StringComparison.Ordinal) == true) return first;
        int remaining = 5500 - (int)clock.ElapsedMilliseconds;
        if (remaining < 200)
            return first.Success ? first with { Unstable = true, Error = UiText.Get("Не хватило времени на повторный замер") } : first;
        var second = await ProbeTargetAsync(client, target, Math.Min(3500, remaining), ct).ConfigureAwait(false);
        if (!first.Success || !second.Success || (!confirm && !LargeSpread(first.LatencyMs, second.LatencyMs)))
            return Aggregate(first, second);

        ct.ThrowIfCancellationRequested();
        var third = await ProbeTargetAsync(client, target, 2500, ct).ConfigureAwait(false);
        return Aggregate(first, second, third);
    }

    private static async Task<ProbeResult> ProbeTargetAsync(
        HttpClient client,
        ProbeTarget target,
        int timeoutMs,
        CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeoutMs);
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, target.Url);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);


            if (!AcceptStatus(target.ShortName, resp.StatusCode))
                return new(target.ShortName, false, 0, $"HTTP {(int)resp.StatusCode} ({resp.StatusCode})");

            // Check a short prefix only. An HTML block page can also have HTTP status 200.
            string type = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            var stream = await resp.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            if (!await ReadValidContentAsync(stream, target.ShortName, type, limit.Token).ConfigureAwait(false))
                return new(target.ShortName, false, 0, UiText.Format($"Неожиданный ответ ({type}, HTTP 200)"));
            return new(target.ShortName, true, (int)sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult(target.ShortName, false, 0, UiText.Format($"тайм-аут через {sw.ElapsedMilliseconds} мс"));
        }
        catch (HttpRequestException ex)
        {
            string cause = ex.GetBaseException() is SocketException socket
                ? socket.SocketErrorCode.ToString() : ex.GetBaseException().Message;
            return new ProbeResult(target.ShortName, false, 0, $"{ex.HttpRequestError} ({cause})");
        }
        catch (Exception ex)
        {
            return new ProbeResult(target.ShortName, false, 0, ex.Message);
        }
    }

    // Most HTML responses identify the service in the first block. Keep the full
    // 16 KiB validation window for later markers, including those split across reads.
    internal static async Task<bool> ReadValidContentAsync(System.IO.Stream stream, string target, string type, CancellationToken ct)
    {
        int size = target switch { "YT-Img" or "DC-CDN" => 12, "Discord" => 1024, _ => 16384 };
        byte[] prefix = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            int n = 0;
            while (n < size)
            {
                int block = Math.Min(4096, size - n);
                int read = await stream.ReadAtLeastAsync(prefix.AsMemory(n, block), block, false, ct).ConfigureAwait(false);
                if (read == 0) break;
                n += read;
                if (ValidContent(target, type, prefix.AsSpan(0, n))) return true;
                if (read < block) break;
            }
            return false;
        }
        finally { ArrayPool<byte>.Shared.Return(prefix); }
    }

    private static bool ValidContent(string target, string type, ReadOnlySpan<byte> prefix)
    {
        if (target == "DC-CDN")
            return type == "image/png" && prefix is [0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10, ..];
        if (target == "YT-Img")
            return type.StartsWith("image/", StringComparison.Ordinal) &&
                (prefix is [0xff, 0xd8, 0xff, ..] || prefix is [0x89, 0x50, 0x4e, 0x47, ..] ||
                 (prefix.Length >= 12 && prefix.StartsWith("RIFF"u8) && prefix[8..].StartsWith("WEBP"u8)));
        if (target == "Discord")
        {
            if (type != "application/json") return false;
            try
            {
                var json = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,string>>(prefix);
                return json?.TryGetValue("url", out var url) == true &&
                    Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "wss" &&
                    (uri.Host == "gateway.discord.gg" || uri.Host.EndsWith(".discord.gg", StringComparison.Ordinal));
            }
            catch (System.Text.Json.JsonException) { return false; }
        }
        if (type != "text/html") return false;
        char[] chars = ArrayPool<char>.Shared.Rent(prefix.Length);
        try
        {
            int length = System.Text.Encoding.UTF8.GetChars(prefix, chars);
            bool Has(string marker) => MemoryExtensions.Contains(chars.AsSpan(0, length), marker.AsSpan(), StringComparison.OrdinalIgnoreCase);
            return target switch
            {
                "YT" => Has("ytcfg") || Has("ytimg.com/") || Has("ytd-app"),
                "X" => Has("twimg.com/") || Has("__INITIAL_STATE__") || Has("twitter-site-verification"),
                _ => false
            };
        }
        finally { ArrayPool<char>.Shared.Return(chars); }
    }

    internal static bool AcceptStatus(string target, HttpStatusCode status) =>
        status == HttpStatusCode.OK && target is "YT" or "YT-Img" or "Discord" or "DC-CDN" or "X";

    internal static AdaptivePlan? PlanFor(IReadOnlyList<StrategyTestResult> results)
    {
        var usable = results.Where(r => !r.EngineCrashed && !r.Strategy.IsPersonal).ToArray();
        if (PickBest(usable) is not { } best) return null;
        // Sources are independent. The same profile may win any number of probes.
        string Source(string service) => usable
            .SelectMany(r => r.Probes.Where(p => p.ShortName == service && p.Success)
                .Select(p => (r.Strategy.ShortCode, Probe: p)))
            .OrderBy(t => t.Probe.StabilityRank)
            .ThenBy(t => t.Probe.LatencyMs)
            .ThenByDescending(t => t.ShortCode == best.Strategy.ShortCode)
            .Select(t => t.ShortCode).FirstOrDefault() ?? best.Strategy.ShortCode;
        return new(best.Strategy.ShortCode, Source("YT"), Source("YT-Img"), Source("Discord"), Source("X"), Source("DC-CDN"));
    }

    internal static bool PreservesCoverage(StrategyTestResult candidate, StrategyTestResult baseline) =>
        !candidate.EngineCrashed && candidate.HasMainService &&
        baseline.Probes.Where(p => p.Success).All(p => candidate.Probes.Any(q =>
            q.ShortName == p.ShortName && q.Success && q.StabilityRank <= p.StabilityRank));

    public static StrategyTestResult? PickBest(IEnumerable<StrategyTestResult> results)
    {
        return results
            .Where(r => !r.EngineCrashed && r.HasMainService)
            .OrderByDescending(r => r.StableCount)
            .ThenByDescending(r => r.PassedCount)
            .ThenBy(r => r.AvgLatencyMs)
            .FirstOrDefault();
    }
}
