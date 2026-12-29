using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ZapretUI.Services;

internal static class VpnServerChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        static HttpResponseMessage Reply(int length)
        {
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[length]) };
            result.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return result;
        }
        check(VpnSpeedProbe.Rate(2_000_000, TimeSpan.FromSeconds(.5)) == 32, "VPN decimal Mbit/s");
        check(double.IsFinite(VpnSpeedProbe.Rate(1024, TimeSpan.Zero)), "VPN finite speed on a very short response");
        int progress = 0;
        var valid = new Endpoint((n, _) => Reply(n));
        using (var client = new HttpClient(valid))
        {
            var result = await VpnSpeedProbe.DownloadAsync(client, false, default, n => progress += n);
            check(result is { Failure: SpeedFailure.None, Mbps: > 0 } && result.Bytes == progress &&
                progress == VpnSpeedProbe.BytesPerServer, "VPN speed, budget and progress");
            check(valid.Calls == 2, "VPN warmup then one sample");
        }
        var warmup = new Endpoint((n, _) => Reply(n));
        using (var client = new HttpClient(warmup))
        {
            var result = await VpnSpeedProbe.DownloadAsync(client, true, default);
            check(result is { Failure: SpeedFailure.None, Mbps: null, Bytes: VpnSpeedProbe.ProbeBytes } &&
                warmup.Calls == 1, "VPN switch does not run a full download");
        }
        var beforeRoutes = new Endpoint((n, _) => Reply(n));
        using (var client = new HttpClient(beforeRoutes))
        {
            await VpnSpeedProbe.VerifyBeforeRoutingAsync(client,default);
            check(beforeRoutes.Calls==1,"full mode requires a successful short transfer");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try { await VpnSpeedProbe.VerifyBeforeRoutingAsync(client,cancel.Token); check(false,"route change after cancellation"); }
            catch(OperationCanceledException) { check(beforeRoutes.Calls==1,"user cancel stops preflight"); }
        }
        foreach(var code in new[]{ HttpStatusCode.TooManyRequests, HttpStatusCode.BadGateway, HttpStatusCode.TemporaryRedirect })
        {
            using var client = new HttpClient(new Endpoint((_,_)=>new HttpResponseMessage(code)));
            try { await VpnSpeedProbe.VerifyBeforeRoutingAsync(client,default); check(false,"route change on failure"); }
            catch(AiServices.ConfigError e) { check(e.Message.Contains("Cloudflare",StringComparison.OrdinalIgnoreCase),
                "failed VPN preflight does not allow full mode: "+code); }
        }
        async Task Fails(Func<int, HttpResponseMessage> response, SpeedFailure reason, string name)
        {
            var server = new Endpoint((n, _) => response(n));
            using var client = new HttpClient(server);
            var result = await VpnSpeedProbe.DownloadAsync(client, false, default);
            check(result.Mbps == null && result.Failure == reason && server.Calls == 1, name);
        }
        await Fails(_ => new HttpResponseMessage(HttpStatusCode.Redirect), SpeedFailure.BadResponse, "VPN excludes redirects");
        await Fails(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests), SpeedFailure.RateLimited, "VPN honours rate limiting");
        await Fails(n => Reply(n + 1), SpeedFailure.BadResponse, "VPN excessive response size");
        await Fails(n => Reply(n - 1), SpeedFailure.BadResponse, "VPN truncated response size");
        await Fails(n => { var r = Reply(n); r.Content.Headers.ContentType = new("text/html"); return r; },
            SpeedFailure.BadResponse, "VPN excludes block page");
        await Fails(n => { var r = Reply(n); r.Content.Headers.ContentEncoding.Add("gzip"); return r; },
            SpeedFailure.BadResponse, "VPN excludes compressed response");
        await Fails(n => { var r = Reply(n - 33); r.Content.Headers.ContentLength = n; return r; },
            SpeedFailure.Interrupted, "VPN verifies actual body");
        await Fails(n => { var r = Reply(n + 33); r.Content.Headers.ContentLength = null; return r; },
            SpeedFailure.BadResponse, "VPN caps a chunked body");
        await Fails(_ => throw new HttpRequestException(), SpeedFailure.NoResponse, "VPN handshake failure");
        await Fails(_ => throw new OperationCanceledException(), SpeedFailure.Timeout, "VPN operation timeout");
        using (var stop = new CancellationTokenSource())
        using (var client = new HttpClient(new Endpoint((n, _) => Reply(n))))
        {
            try
            {
                await VpnSpeedProbe.DownloadAsync(client, false, stop.Token, _ => stop.Cancel());
                check(false, "VPN download ignored stop");
            }
            catch (OperationCanceledException) { check(true, "VPN stop before sample"); }
        }

        if (OperatingSystem.IsWindows())
        {
            int v4 = NetworkInterface.LoopbackInterfaceIndex;
            int? v6 = Socket.OSSupportsIPv6 ? NetworkInterface.IPv6LoopbackInterfaceIndex : null;
            foreach (var address in v6.HasValue ? new[] { IPAddress.Loopback, IPAddress.IPv6Loopback } : [IPAddress.Loopback])
            {
                using var loop = new TcpListener(address, 0);
                loop.Start();
                var endpoint = (address.ToString(), ((IPEndPoint)loop.LocalEndpoint).Port);
                check(await AiServerView.MeasureAsync(endpoint, default, false, v4, v6) > 0,
                    "VPN latency on selected adapter " + address.AddressFamily);
                check(await AiServerView.MeasureAsync(endpoint, default, false, -1, -1) == null,
                    "VPN latency never falls back to default route " + address.AddressFamily);
                check(await AiServerView.MeasureAsync(endpoint, default, true, v4, v6) == null,
                    "Subscription cannot probe local servers " + address.AddressFamily);
            }
        }

        // Test the production state transitions, without contacts with external servers or Windows routing.
        async Task Change(ServerChange expected, string sequence, bool preflight = true,
            bool started = true, bool commit = true, bool restore = true, string? interrupt = null)
        {
            using var stop = new CancellationTokenSource();
            var steps = "";
            Task<bool> Step(string name, bool value)
            {
                steps += name;
                if (interrupt == "cancel:" + name) stop.Cancel();
                if (interrupt == "error:" + name) throw new InvalidOperationException();
                return Task.FromResult(value);
            }
            var result = await VpnProfileSwitch.RunAsync(
                () => Step("P", preflight), () => Step("C", started),
                () => { steps += "S"; if (!commit) throw new InvalidOperationException(); },
                () => Step("R", restore), stop.Token);
            check(result == expected && steps == sequence, $"VPN switch {expected} {sequence} {interrupt}");
        }
        await Change(ServerChange.Kept, "P", preflight:false);
        await Change(ServerChange.Kept, "P", interrupt:"error:P");
        await Change(ServerChange.Connected, "PCS");
        await Change(ServerChange.Restored, "PCR", started:false);
        await Change(ServerChange.Restored, "PCR", interrupt:"error:C");
        await Change(ServerChange.Restored, "PCSR", commit:false);
        await Change(ServerChange.RestoreFailed, "PCR", started:false, restore:false);
        await Change(ServerChange.RestoreFailed, "PCR", started:false, interrupt:"error:R");
        await Change(ServerChange.Cancelled, "P", interrupt:"cancel:P");
        await Change(ServerChange.Cancelled, "PC", interrupt:"cancel:C");
        await Change(ServerChange.Cancelled, "PCR", started:false, interrupt:"cancel:R");
    }

    private sealed class Endpoint(Func<int, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int amount = ++Calls == 1 ? VpnSpeedProbe.ProbeBytes : VpnSpeedProbe.SampleBytes;
            if (request.RequestUri?.AbsoluteUri != $"https://speed.cloudflare.com/__down?bytes={amount}" ||
                request.Method != HttpMethod.Get || request.Headers.Authorization != null || request.Headers.Contains("Cookie"))
                throw new InvalidOperationException("Unexpected test request");
            return Task.FromResult(respond(amount, Calls));
        }
    }
}
