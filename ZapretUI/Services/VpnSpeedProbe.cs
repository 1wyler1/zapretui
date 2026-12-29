using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;

namespace ZapretUI.Services;

internal enum SpeedFailure { None, NoResponse, Endpoint, Timeout, RateLimited, BadResponse, Interrupted }

internal readonly record struct SpeedSample(double? Mbps, long Bytes, SpeedFailure Failure)
{
    internal static SpeedSample Failed(SpeedFailure reason, long bytes = 0) => new(null, bytes, reason);
}

// One short, bounded, sequential download per profile. Never change system proxy settings
// or follow redirects. A successful handshake alone does not count as a sample.
internal static class VpnSpeedProbe
{
    internal const string Host = "speed.cloudflare.com";
    internal const int ProbeBytes = 1024;
    internal const int SampleBytes = 2_000_000;
    internal const int BytesPerServer = SampleBytes + ProbeBytes;

    internal static HttpClient Client(int port)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        return new HttpClient(new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy("http://127.0.0.1:" + port),
            UseCookies = false,
            AllowAutoRedirect = false,
            MaxResponseHeadersLength = 32,
            MaxConnectionsPerServer = 1
        });
    }

    internal static double Rate(int bytes, TimeSpan elapsed) =>
        bytes * 8d / (Math.Max(1d, elapsed.TotalMilliseconds) * 1000d);

    // Do not change Windows routes just because a local Xray process opened a port.
    internal static async Task VerifyBeforeRoutingAsync(HttpClient client, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(7));
        SpeedFailure failure;
        try { failure = (await DownloadAsync(client, true, limit.Token).ConfigureAwait(false)).Failure; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { failure = SpeedFailure.Timeout; }
        ct.ThrowIfCancellationRequested();
        if (failure == SpeedFailure.None) return;
        throw new AiServices.ConfigError(failure == SpeedFailure.RateLimited
            ? UiText.English ? "Cloudflare rate limit. Retry later. Routes unchanged."
                : "Обнаружен лимит Cloudflare. Повторите позже. Маршруты не изменены."
            : UiText.English ? "VPN preflight failed. Check the server and access to speed.cloudflare.com. Routes unchanged."
                : "Проверка VPN не прошла. Проверьте сервер и доступ к speed.cloudflare.com. Маршруты не изменены.");
    }

    internal static async Task<SpeedSample> DownloadAsync(HttpClient client, bool probeOnly,
        CancellationToken token, Action<int>? received = null)
    {
        long bytes = 0;
        try
        {
            // Warm up the tunnel and the HTTPS connection outside the timed transfer.
            var buffer = new byte[64 * 1024];
            foreach (int target in new[] { ProbeBytes, SampleBytes })
            {
                token.ThrowIfCancellationRequested();
                var clock = Stopwatch.StartNew();
                using var response = await client.GetAsync($"https://{Host}/__down?bytes={target}",
                    HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    return SpeedSample.Failed(SpeedFailure.RateLimited, bytes);
                string? type = response.Content.Headers.ContentType?.MediaType;
                if (response.StatusCode != HttpStatusCode.OK ||
                    response.Content.Headers.ContentLength is long length && length != target ||
                    response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(type,"text/html", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(type,"application/json", StringComparison.OrdinalIgnoreCase))
                    return SpeedSample.Failed(SpeedFailure.BadResponse, bytes);

                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                int total = 0;
                while (total < target)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(target - total, buffer.Length)), token)
                        .ConfigureAwait(false);
                    if (n == 0) return SpeedSample.Failed(SpeedFailure.Interrupted, bytes);
                    total += n;
                    bytes += n;
                    received?.Invoke(n);
                }
                var elapsed = clock.Elapsed;
                if (response.Content.Headers.ContentLength == null &&
                    await stream.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                    return SpeedSample.Failed(SpeedFailure.BadResponse, bytes);
                if (probeOnly) return new(null, bytes, SpeedFailure.None);
                if (target == SampleBytes) return new(Rate(total, elapsed), bytes, SpeedFailure.None);
            }
            return SpeedSample.Failed(SpeedFailure.NoResponse, bytes);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return SpeedSample.Failed(SpeedFailure.Timeout, bytes);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            token.ThrowIfCancellationRequested();
            return SpeedSample.Failed(bytes > 0 ? SpeedFailure.Interrupted : SpeedFailure.NoResponse, bytes);
        }
    }
}

internal enum ServerChange { Connected, Kept, Restored, RestoreFailed, Cancelled }

internal static class VpnProfileSwitch
{
    // Callbacks run on the UI thread. Keep the previous connection and saved selection
    // intact until the candidate has proven it can actually deliver an HTTPS response.
    internal static async Task<ServerChange> RunAsync(Func<Task<bool>> preflight, Func<Task<bool>> connect,
        Action commit, Func<Task<bool>> restore, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!await preflight()) return ct.IsCancellationRequested ? ServerChange.Cancelled : ServerChange.Kept;
        }
        catch { return ct.IsCancellationRequested ? ServerChange.Cancelled : ServerChange.Kept; }
        if (ct.IsCancellationRequested) return ServerChange.Cancelled;
        try
        {
            if (await connect())
            {
                ct.ThrowIfCancellationRequested();
                commit();
                return ServerChange.Connected;
            }
        }
        catch { /* Selection storage or the live connection failed. Roll back below. */ }
        if (ct.IsCancellationRequested) return ServerChange.Cancelled;
        try
        {
            bool ok = await restore();
            return ct.IsCancellationRequested ? ServerChange.Cancelled :
                ok ? ServerChange.Restored : ServerChange.RestoreFailed;
        }
        catch { return ct.IsCancellationRequested ? ServerChange.Cancelled : ServerChange.RestoreFailed; }
    }
}
