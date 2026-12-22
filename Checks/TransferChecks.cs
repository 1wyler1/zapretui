using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using ZapretUI.Services;

internal static class TransferChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var youtube = StrategyTester.TransferTargets.Single(t => t.ShortName == "YT");
        var discord = StrategyTester.TransferTargets.Single(t => t.ShortName == "Discord");
        byte[] page = Encoding.UTF8.GetBytes("<html>ytcfg.set({})".PadRight(65536));
        byte[] gateway = Encoding.UTF8.GetBytes("""{"url":"wss://gateway.discord.gg"}""");
        async Task<HealthItem> RunBody(Stream stream, ProbeTarget? target = null, string type = "text/html",
            int pause = 1000, int idle = 1500, int total = 5000, long? size = null, CancellationToken ct = default)
        {
            using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new(type);
            if (size.HasValue) response.Content.Headers.ContentLength = size;
            using var client = new HttpClient(new SequenceHandler([response]));
            return await HealthCheck.MeasureTransfer(client, target ?? youtube, ct, idle, total, pauseMs: pause);
        }

        bool english = UiText.English;
        try
        {
            UiText.SetLanguage("ru");
            var full = await RunBody(new MemoryStream(page));
            check(full.Level == HealthLevel.Ok && full.Detail.Contains("65536 Б") &&
                full.Detail.Contains("первые данные") && full.Detail.Contains("заголовки"), "Transfer metrics");
            var zero = await RunBody(new MemoryStream());
            check(zero.Warning && zero.Detail.Contains("пуст"), "Empty transfer");
            var noData = await RunBody(new IncompleteBody([]), idle: 100);
            check(noData.Warning && noData.Detail.Contains("данные не пришли"), "Headers only");
            var stopped = await RunBody(new IncompleteBody(page), idle: 100);
            check(stopped.Warning && stopped.Detail.Contains("65536 Б") && stopped.Detail.Contains("остановилась"),
                "Stall beyond quick check threshold");
            var deadline = await RunBody(new IncompleteBody(page), total: 100);
            check(deadline.Warning && deadline.Detail.Contains("общее время"), "Total deadline independent from idle timer");
            var slow = await RunBody(new PauseStream(page), pause: 30);
            check(slow.Warning && slow.Detail.Contains("после длинной паузы") && slow.Detail.Contains("65536 Б"),
                "Recovered gap after first block");
            var lateFirst = await RunBody(new PauseStream(page, 0), pause: 30);
            check(lateFirst.Warning && lateFirst.Detail.Contains("Первые данные пришли"), "Delayed initial data");
            var shortBody = await RunBody(new MemoryStream(page), size: 70000);
            check(shortBody.Warning && shortBody.Detail.Contains("часть"), "Shorter than promised body");
            var capped = await RunBody(new IncompleteBody(page.Concat(new byte[200000]).ToArray()));
            check(capped.Level == HealthLevel.Ok && capped.Detail.Contains("262144 Б") &&
                capped.Detail.Contains("Начало страницы"), "Bounded sample indicated");
            var api = await RunBody(new MemoryStream(gateway), discord, "application/json");
            check(api.Level == HealthLevel.Ok, "Deep Discord Gateway");
            check((await RunBody(new MemoryStream(new byte[4097]), discord, "application/json")).Warning, "Oversize API");
            check((await RunBody(new MemoryStream(page), discord)).Warning, "Wrong MIME");
            var invalid = await RunBody(new MemoryStream(Encoding.UTF8.GetBytes("<html>private-body".PadRight(64000))));
            check(invalid.Warning && invalid.Detail.Contains("не прошли"), "Blocked HTML");
            var broken = await RunBody(new BrokenStream(page));
            check(broken.Warning && broken.Detail.Contains("Ошибка чтения") && broken.Detail.Contains("16384 Б"), "Read failure");
            using var cancel = new CancellationTokenSource();
            var pending = RunBody(new IncompleteBody(page), ct: cancel.Token);
            cancel.Cancel();
            try { await pending; check(false, "Transfer cancellation expected"); }
            catch (OperationCanceledException) { check(true, "User cancellation propagated"); }
            var report = HealthCheck.Report([broken, invalid, stopped], true, true);
            check(report.Contains("LOCAL+NETWORK+TRANSFER") && report.Contains("остановилась") &&
                !report.Contains("private-") && !report.Contains("https://"), "Report excludes raw body and exception");
            check(!HealthCheck.Report([full],true).Contains("+TRANSFER"), "Lightweight mode unchanged");
            UiText.SetLanguage("en");
            using var limit = new HttpClient(new SequenceHandler([new(HttpStatusCode.TooManyRequests)]));
            var rate = await HealthCheck.MeasureTransfer(limit, discord, default);
            check(rate.Warning && rate.Detail.Contains("429") && rate.Detail.Contains("Rate limited"), "No retry on 429");
            using var noHeaders = new HttpClient(new WaitingHandler());
            var timeout = await HealthCheck.MeasureTransfer(noHeaders, youtube, default, totalMs: 100);
            check(timeout.Warning && timeout.Detail.Contains("before headers"), "Timeout before headers");
            var en = await RunBody(new MemoryStream(page));
            check(en.Detail.Contains("first data") && UiText.Get("Глубокая проверка") == "Deep check" &&
                HealthCheck.Report([en], true, true).Contains("video playback"), "English deep report");
        }
        finally { UiText.SetLanguage(english ? "en" : "ru"); }
    }

    private sealed class PauseStream(byte[] data, int offset = 16384) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position == offset) await Task.Delay(80, ct);
            return await base.ReadAsync(buffer, ct);
        }
    }

    private sealed class BrokenStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Position == 0 ? base.ReadAsync(buffer, ct) : throw new IOException("private-error");
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }
}
