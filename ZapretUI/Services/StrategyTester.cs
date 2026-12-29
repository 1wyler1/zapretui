using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace ZapretUI.Services;

public sealed record ProbeTarget(string ShortName, string Url);

public sealed record ProbeResult(string ShortName, bool Success, int LatencyMs, string? Error = null, bool Unstable = false, bool TwoOfThree = false)
{
    public bool ThreeSucceeded { get; init; }
    // A separate TLS check can lower the overall rank even after 2/2 or 3/3 HTTP replies.
    internal string? HttpRatioBeforeTlsWarning { get; init; }
    internal string HttpRatio => HttpRatioBeforeTlsWarning ??
        (ThreeSucceeded ? "3/3" : TwoOfThree ? "2/3" : Unstable ? "1/2" : "2/2");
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
        new("YT-Img", "https://i.ytimg.com/vi/dQw4w9WgXcQ/sddefault.jpg"),
        new("Discord", "https://discord.com/api/v10/gateway"),
        new("DC-CDN", "https://cdn.discordapp.com/embed/avatars/0.png"),
        new("X", "https://x.com/")
    ];
    private const string VideoCdnHost = "googlevideo.com";

    internal static HttpClient CreateProbeClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            MaxResponseDrainSize = 0,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            MaxConnectionsPerServer = 2,
            // Use the system address order, falling back to clean DNS if the ISP spoofs NXDOMAIN.
            ConnectCallback = async (context, token) =>
            {
                var endpoint = context.DnsEndPoint;
                var ips = await ProbeDns.ResolveAsync(endpoint.Host, token).ConfigureAwait(false);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(ips, endpoint.Port, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            },
            AutomaticDecompression = DecompressionMethods.All
        };

        var client = new HttpClient(handler)
        {
            Timeout = timeout
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return client;
    }

    internal static IReadOnlyList<ProbeTarget> TransferTargets { get; } = Array.AsReadOnly(Targets);
    public static int TargetCount => Targets.Length;

    internal static bool IsSyntheticAddress(IPAddress address) =>
        (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).GetAddressBytes() is [198, 18 or 19, _, _];

    internal bool UsedBackupDns { get; private set; }
    internal bool SyntheticDns { get; private set; }

    public async Task WarmUpDnsAsync(Action<string>? log, CancellationToken ct)
    {
        _log = log;
        ProbeDns.ClearCache();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        UsedBackupDns = SyntheticDns = false;
        int syntheticHosts = 0, fallbackHosts = 0;
        var hosts = Targets.Select(t => new Uri(t.Url).Host).Append(VideoCdnHost).Distinct();

        await Task.WhenAll(hosts.Select(WarmAsync));
        ct.ThrowIfCancellationRequested();
        UsedBackupDns = fallbackHosts > 0;
        SyntheticDns = syntheticHosts >= 2;
        if (SyntheticDns)
            log?.Invoke(UiText.Get("[DNS] Несколько сайтов получили служебные адреса. VPN может влиять на результаты. Для проверки сети провайдера отключите внешний VPN и повторите тест."));

        async Task WarmAsync(string host)
        {
            try
            {
                var (ips, usedFallback) = await ProbeDns.ResolveWithStatusAsync(host, deadline.Token).ConfigureAwait(false);
                if (ips.Length > 0 && ips.All(IsSyntheticAddress)) Interlocked.Increment(ref syntheticHosts);
                if (usedFallback)
                {
                    Interlocked.Increment(ref fallbackHosts);
                    log?.Invoke(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [DNS] Системный DNS не вернул адрес для {host} — для проверки использован резервный DNS."));
                }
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
                if (host is "i.ytimg.com" or "www.youtube.com" or VideoCdnHost)
                    log?.Invoke(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [DNS] Не удалось получить адрес для {host}"));
            }
        }
    }

    public async Task<StrategyTestResult> TestStrategyAsync(
        ZapretRunner runner,
        StrategyItem strategy,
        bool gameFilter,
        bool telegramBypass,
        CancellationToken ct) =>
        await TestStrategyAsync(runner, strategy, gameFilter, telegramBypass, ct, null).ConfigureAwait(false);

    internal async Task<StrategyTestResult> TestStrategyAsync(
        ZapretRunner runner, StrategyItem strategy, bool gameFilter, bool telegramBypass,
        CancellationToken ct, VideoStallSample.Endpoint? recent)
    {
        ct.ThrowIfCancellationRequested();
        if (!await runner.StartForTestAsync(strategy, gameFilter, telegramBypass, ct).ConfigureAwait(false))
        {
            return new StrategyTestResult(
                strategy,
                EngineCrashed: true,
                Targets.Select(t => new ProbeResult(t.ShortName, false, 0)).ToList(),
                runner.LastError);
        }

        using var client = CreateProbeClient(TimeSpan.FromSeconds(5));
        var tasks = Targets.Select(target => ProbeWithBrowserTlsAsync(client, target, strategy.ShortCode == "S1", ct, recent)).ToArray();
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
              $" ({r.HttpRatio})" +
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

    internal static ProbeResult CombineWithTls(ProbeResult http, params (string Label, ProbeResult Tls)[] checks)
    {
        if (!http.Success) return http;
        foreach (var (label, tls) in checks)
        {
            if (!tls.Success)
                return http with
                {
                    Success = false, LatencyMs = 0, Unstable = false, TwoOfThree = false, ThreeSucceeded = false,
                    Error = $"{label}: {tls.Error}"
                };
        }
        // Each TLS probe is a pair. A failed repeat is worse than a spike or 2/3 HTTP.
        // Keep the original HTTP evidence, including any rate-limit response.
        if (!checks.Any(c => c.Tls.Unstable)) return http;
        var warnings = checks.Where(c => c.Tls.Unstable).Select(c => $"{c.Label}: {c.Tls.Error}");
        string detail = string.Join(" · ", warnings);
        return http with
        {
            Unstable = true, ThreeSucceeded = false, TwoOfThree = false,
            HttpRatioBeforeTlsWarning = http.HttpRatio,
            Error = string.IsNullOrEmpty(http.Error) ? detail : $"{http.Error} · {detail}"
        };
    }

    internal static async Task<VideoStallSample.Endpoint?> ValidateVideoAsync(
        VideoStallSample.Endpoint? sample, CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        if (sample == null || !VideoRelay.IsMediaHost(sample.Host) || !ProbeDns.ValidHost(sample.Host) ||
            !VideoRelay.PublicAddress(sample.Address)) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(1500);
        try
        {
            var ips = await (resolve ?? ProbeDns.ResolveAsync)(sample.Host, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            return ips.Contains(sample.Address) ? sample : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { return null; }
    }

    // Same observed endpoint for every candidate. The main HTTPS and TLS
    // checks stay intact. One silent edge is weak evidence, never a site outage.
    private static async Task<bool> RecentVideoRepliesAsync(VideoStallSample.Endpoint? sample, CancellationToken ct)
    {
        if (sample == null) return true;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(1250);
        for (int i = 0; i < 2; i++)
        {
            using var pass = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            pass.CancelAfter(600);
            try
            {
                var result = await BrowserTlsProbe.ProbeEndpointAsync("YT", sample.Host, [sample.Address], 443, pass.Token)
                    .ConfigureAwait(false);
                if (result.Success) return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException) { }
        }
        ct.ThrowIfCancellationRequested();
        return false;
    }

    internal static ProbeResult WithVideoResult(ProbeResult result, bool replied)
    {
        if (replied || !result.Success) return result;
        string warning = UiText.English ? "Recent video server did not confirm TLS" :
            "Недавний видеосервер не подтвердил TLS";
        return result with
        {
            Unstable = true, ThreeSucceeded = false, TwoOfThree = false,
            HttpRatioBeforeTlsWarning = result.HttpRatio,
            Error = string.IsNullOrEmpty(result.Error) ? warning : $"{result.Error} · {warning}"
        };
    }

    private static async Task<ProbeResult> ProbeWithBrowserTlsAsync(
        HttpClient client, ProbeTarget target, bool confirm, CancellationToken ct, VideoStallSample.Endpoint? recent)
    {
        string host = new Uri(target.Url).Host;
        var httpTask = confirm ? ConfirmStableAsync(client, target, ct) : ProbeTwiceAsync(client, target, ct);
        var hostTlsTask = BrowserTlsProbe.ProbeTwiceAsync(target.ShortName, host, ct);
        if (target.ShortName == "YT")
        {
            var videoTlsTask = BrowserTlsProbe.ProbeTwiceAsync(target.ShortName, VideoCdnHost, ct);
            var recentTask = RecentVideoRepliesAsync(recent, ct);
            await Task.WhenAll(httpTask, hostTlsTask, videoTlsTask, recentTask).ConfigureAwait(false);
            return WithVideoResult(CombineWithTls(
                await httpTask.ConfigureAwait(false),
                ("TLS 1.3 (2-seg)", await hostTlsTask.ConfigureAwait(false)),
                ("googlevideo.com TLS", await videoTlsTask.ConfigureAwait(false))), await recentTask.ConfigureAwait(false));
        }
        await Task.WhenAll(httpTask, hostTlsTask).ConfigureAwait(false);
        return CombineWithTls(
            await httpTask.ConfigureAwait(false),
            ("TLS 1.3 (2-seg)", await hostTlsTask.ConfigureAwait(false)));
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
        bool readingBody = false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, target.Url);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);


            if (!AcceptStatus(target.ShortName, resp.StatusCode))
                return new(target.ShortName, false, 0, $"HTTP {(int)resp.StatusCode} ({resp.StatusCode})");

            readingBody = true;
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
            return new ProbeResult(target.ShortName, false, 0, readingBody
                ? UiText.Format($"HTTP 200, загрузка не завершилась за {sw.ElapsedMilliseconds} мс")
                : UiText.Format($"тайм-аут через {sw.ElapsedMilliseconds} мс"));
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

    internal static int BodyLimit(string target, string type, bool deep = false)
    {
        const int assetLimit = 64 * 1024;
        return (target, type) switch
        {
            ("YT", "text/html") => 256 * 1024,
            ("X", "text/html") => (deep ? 128 : 96) * 1024,
            ("Discord", "application/json") => 4096 + 1,
            ("DC-CDN", "image/png") => assetLimit + 1,
            ("YT-Img", "image/jpeg" or "image/webp" or "image/png") => assetLimit + 1,
            _ => 0
        };
    }

    // Sample web pages, but require EOF for the much smaller, fixed assets and Gateway JSON.
    // ReadAtLeastAsync waits for either the whole sample or a clean EOF, not just a marker.
    internal static async Task<bool> ReadValidContentAsync(System.IO.Stream stream, string target, string type, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int size = BodyLimit(target, type);
        if (size == 0) return false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            int n = await stream.ReadAtLeastAsync(buffer.AsMemory(0, size), size, false, ct).ConfigureAwait(false);
            if (n == size && target is not ("YT" or "X")) return false;
            return ValidContent(target, type, buffer.AsSpan(0,n));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static bool ValidContent(string target, string type, ReadOnlySpan<byte> data)
    {
        if (type == "image/png") return CompletePng(data);
        if (type == "image/jpeg")
            return data.Length > 32 && data is [0xff, 0xd8, 0xff, .., 0xff, 0xd9]
                && data.IndexOf((ReadOnlySpan<byte>)[0xff, 0xda]) >= 0;
        if (type == "image/webp") return CompleteWebP(data);
        if (target == "Discord")
        {
            try
            {
                var json = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,string>>(data);
                return json?.TryGetValue("url", out var url) == true &&
                    Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "wss" &&
                    uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Host == "gateway.discord.gg";
            }
            catch (System.Text.Json.JsonException) { return false; }
        }

        if (data.Length < (target == "YT" ? 16384 : 1024)) return false;
        char[] chars = ArrayPool<char>.Shared.Rent(data.Length);
        try
        {
            int length = System.Text.Encoding.UTF8.GetChars(data, chars);
            bool Has(string marker) => MemoryExtensions.Contains(chars.AsSpan(0, length), marker.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (!Has("<html") && !Has("<!doctype html")) return false;
            return target switch
            {
                "YT" => (data.Length >= 32768 || Has("</html>")) &&
                    (Has("ytcfg.") || Has("<ytd-app") || Has("ytInitialData") ||
                     (Has("ytimg.com/") && Has("youtube.com/"))),
                "X" => Has("twimg.com/") || Has("__INITIAL_STATE__") || Has("twitter-site-verification"),
                _ => false
            };
        }
        finally { ArrayPool<char>.Shared.Return(chars); }
    }

    // Walk bounded chunks without decompressing untrusted image data.
    private static bool CompleteWebP(ReadOnlySpan<byte> data)
    {
        if (data.Length < 30 || !data.StartsWith("RIFF"u8) || !data[8..].StartsWith("WEBP"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != data.Length - 8) return false;
        data = data[12..];
        bool pixels = false;
        while (data.Length >= 8)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            int padding = (int)(size & 1);
            if (size > data.Length - 8 - padding) return false;
            if (data.StartsWith("VP8 "u8) && size >= 10 && data[11..14] is [0x9d,0x01,0x2a] ||
                data.StartsWith("VP8L"u8) && size >= 5 && data[8] == 0x2f) pixels = true;
            data = data[(8 + (int)size + padding)..];
        }
        return pixels && data.IsEmpty;
    }

    private static bool CompletePng(ReadOnlySpan<byte> data)
    {
        if (data is not [137,80,78,71,13,10,26,10, ..]) return false;
        data = data[8..];
        bool first = true, pixels = false;
        while (data.Length >= 12)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(data);
            if (size > data.Length - 12) return false;
            var kind = data.Slice(4,4);
            if (first && (!kind.SequenceEqual("IHDR"u8) || size != 13)) return false;
            first = false;
            if (kind.SequenceEqual("IDAT"u8) && size > 0) pixels = true;
            if (kind.SequenceEqual("IEND"u8))
                return pixels && size == 0 && data.Length == 12 && BinaryPrimitives.ReadUInt32BigEndian(data[8..]) == 0xAE426082;
            data = data[(12 + (int)size)..];
        }
        return false;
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

    internal static IEnumerable<ProbeResult> Regressions(StrategyTestResult candidate, StrategyTestResult baseline) =>
        baseline.Probes.Where(p => p.Success && !candidate.Probes.Any(q =>
            q.ShortName == p.ShortName && q.Success && q.StabilityRank <= p.StabilityRank));

    internal static bool PreservesCoverage(StrategyTestResult candidate, StrategyTestResult baseline) =>
        !candidate.EngineCrashed && candidate.HasMainService && !Regressions(candidate, baseline).Any();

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
