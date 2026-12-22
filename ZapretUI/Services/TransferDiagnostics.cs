using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;

namespace ZapretUI.Services;

internal static partial class HealthCheck
{
    // Separate, opt-in GETs. Use the same endpoints and transport as the strategy tests.
    internal static async Task<HealthItem[]> Transfers(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var client = StrategyTester.CreateProbeClient(Timeout.InfiniteTimeSpan);
        return await Task.WhenAll(StrategyTester.TransferTargets.Select(t =>
            MeasureTransfer(client, t, ct))).ConfigureAwait(false);
    }

    internal static async Task<HealthItem> MeasureTransfer(HttpClient client, ProbeTarget target,
        CancellationToken ct, int idleMs = 4000, int totalMs = 12000, int pauseMs = 1000)
    {
        ct.ThrowIfCancellationRequested();
        string name = target.ShortName switch
        {
            "YT" => L("YouTube · страница", "YouTube · page"),
            "YT-Img" => L("Превью YouTube", "YouTube thumbnail"),
            "Discord" => "Discord · API",
            "DC-CDN" => L("Discord · аватар", "Discord · avatar"),
            _ => L("X · страница", "X · page")
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(totalMs);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var watch = Stopwatch.StartNew();
        int bytes = 0;
        long headers = -1, first = -1, last = -1, maxGap = 0;
        string protocol = "";

        HealthItem Finish(string message, HealthLevel level = Warn, bool waiting = false)
        {
            ct.ThrowIfCancellationRequested();
            long elapsed = watch.ElapsedMilliseconds;
            string ms = L("мс", "ms");
            var metrics = new List<string>();
            if (headers >= 0)
            {
                metrics.Add(protocol);
                metrics.Add($"{L("заголовки", "headers")} {headers} {ms}");
                metrics.Add($"{bytes} {L("Б", "B")}");
            }
            if (first >= 0)
            {
                metrics.Add($"{L("первые данные", "first data")} {first} {ms}");
                if (waiting) maxGap = Math.Max(maxGap, elapsed - last);
                metrics.Add($"{L("макс. пауза", "max gap")} {maxGap} {ms}");
            }
            metrics.Add($"{L("всего", "total")} {elapsed} {ms}");
            return new(name, message + "\n" + string.Join(" · ", metrics), level);
        }

        try
        {
            using var response = await client.GetAsync(target.Url, HttpCompletionOption.ResponseHeadersRead,
                deadline.Token).ConfigureAwait(false);
            headers = watch.ElapsedMilliseconds;
            protocol = $"HTTP/{response.Version} · {(int)response.StatusCode}";
            if (!StrategyTester.AcceptStatus(target.ShortName, response.StatusCode))
                return Finish(response.StatusCode == HttpStatusCode.TooManyRequests
                    ? L("Сервер ограничил частоту запросов", "Rate limited by server")
                    : L("Неожиданный код ответа", "Unexpected response status"));

            string type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            int limit = StrategyTester.BodyLimit(target.ShortName, type, deep: true);
            if (limit == 0) return Finish(L("Неожиданный тип данных", "Unexpected content type"));

            byte[] buffer = ArrayPool<byte>.Shared.Rent(limit);
            try
            {
                idle.CancelAfter(idleMs);
                var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                while (bytes < limit)
                {
                    idle.Token.ThrowIfCancellationRequested();
                    int count = await stream.ReadAsync(buffer.AsMemory(bytes, Math.Min(16384, limit - bytes)),
                        idle.Token).ConfigureAwait(false);
                    long now = watch.ElapsedMilliseconds;
                    idle.Token.ThrowIfCancellationRequested();
                    if (last >= 0) maxGap = Math.Max(maxGap, now - last);
                    if (count == 0) break;
                    if (first < 0) first = now;
                    last = now;
                    bytes += count;
                    idle.CancelAfter(idleMs);
                }
                idle.CancelAfter(Timeout.Infinite);
                idle.Token.ThrowIfCancellationRequested();
                bool sample = bytes == limit;
                if (sample && target.ShortName is not ("YT" or "X"))
                    return Finish(L("Файл превышает лимит проверки", "File exceeds the check limit"));
                if (!sample && response.Content.Headers.ContentLength is long expected && expected != bytes)
                    return Finish(L("Получена только часть ответа", "Incomplete response"));
                if (bytes == 0) return Finish(L("Ответ пуст", "Empty response"));
                if (!StrategyTester.ValidContent(target.ShortName, type, buffer.AsSpan(0, bytes)))
                    return Finish(L("Данные не прошли проверку", "Content validation failed"));

                if (first - headers >= pauseMs)
                    return Finish(L("Первые данные пришли с задержкой", "Delayed first data after headers"));
                if (maxGap >= pauseMs)
                    return Finish(L("Данные проверены после длинной паузы", "Data verified after a long pause"));
                if (headers >= 3000)
                    return Finish(L("Долгое ожидание заголовков", "Long wait for headers"));
                return Finish(sample ? L("Начало страницы проверено", "Page sample verified")
                                     : L("Ответ получен полностью и проверен", "Full response verified"), Ok);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (headers < 0) return Finish(L("Тайм-аут до получения заголовков", "Timed out before headers"));
            if (deadline.IsCancellationRequested)
                return Finish(L("Истекло общее время проверки", "Total time limit reached"), waiting: true);
            return Finish(bytes == 0 ? L("Заголовки получены, данные не пришли", "Headers received, no data")
                                     : L("Передача остановилась", "Transfer stalled"), waiting: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // Do not include exception text, URLs, response content or server-provided headers.
            if (headers >= 0) return Finish(L("Ошибка чтения ответа", "Response read failed"), waiting: true);
            string reason = ex is HttpRequestException http ? http.HttpRequestError.ToString() : "IO";
            return Finish(L("Ошибка до получения заголовков", "Failed before headers") + $" · {reason}");
        }
    }
}
