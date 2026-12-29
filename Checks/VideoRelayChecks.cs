using ZapretUI.Services;

internal static class VideoRelayChecks
{
    internal static void Run(Action<bool,string> check)
    {
        const string cdn = "rr1---sn-a.googlevideo.com";
        check(VideoRelay.MediaExclusions($"^{cdn.ToUpperInvariant()}.  # exact\n{cdn}\n!test\n").SequenceEqual([cdn]),
            "exact video host exclusion, no duplicate");
        check(VideoRelay.MediaExclusions("^googlevideo.com\nnot-googlevideo.com\n").Length == 0,
            "exact parent does not implicitly include media");
        check(VideoRelay.MediaExclusions($"{cdn}\n googlevideo.com  # all").SequenceEqual(["googlevideo.com"]),
            "media parent takes precedence");
        var overlaps = new VideoHealth();
        check(overlaps.Stall(cdn, 10000, 9600) == false, "start a single short cooldown");
        check(overlaps.Decide(cdn, 10001, 9601) == (null, 0, true) && !overlaps.Skip(cdn, 14500),
            "concurrent sibling closes without extending first skip");
        check(overlaps.Stall(cdn, 15100, 14600) == true && overlaps.Skip(cdn, 27099) && !overlaps.Skip(cdn, 27100),
            "a later independent repeat can still extend the skip");
        var retry = new VideoHealth();
        retry.Stall("first", 10000, 9600);
        check(retry.Decide("second", 11500, 10500) == (null, 2500, false) &&
            retry.Decide("second", 13999, 10500) == (null, 1, false) &&
            retry.Decide("second", 14000, 10500) == (false, 0, true), "fallback grace has a hard deadline");
        var stale = new VideoHealth();
        var silent = new VideoStart();
        check(!silent.SilentFastHandshake(0) && silent.Send(1700) && silent.SilentFastHandshake(16) &&
            !silent.SilentFastHandshake(21), "fast silent handshake only after an actual client request");
        check(silent.SilentGrace(16, 1500)==0 && silent.SilentGrace(40,1500)==700 &&
            silent.SilentGrace(120,2200)==0 && silent.SilentGrace(121,2200)==int.MaxValue,
            "bound only extra fallback wait with zero received bytes on a low latency path");
        var transition = new VideoHealth();
        transition.Stall("last-video", 10000, 9000);
        check(transition.Decide("next-video", 12300, 10800, silent.SilentFastHandshake(16)) == (false,0,true),
            "last failed video does not extend an already expired low latency silent handshake");
        silent.Receive(1);
        check(silent.SilentGrace(40,2200)==int.MaxValue, "partial handshake retains full fallback protection");
        check(!silent.SilentFastHandshake(0) && silent.IsHandshakeArmed, "even a partial handshake retains grace");
        silent.Receive(500);
        check(silent.Send(1200) && !silent.SilentFastHandshake(0), "media requests retain grace on fast connections");
        stale.Stall("first", 10000, 9600);
        check(stale.Decide("second", 90000, 10500) == (false, 0, true),
            "old fallback socket has no permanent exemption");
        var success = new VideoHealth();
        success.Stall("first",10000,9100);
        check(!success.Success("first",10200,10300) && !success.Success("second",9900,10500) &&
            success.Success("second",10200,11000) && !success.Success("third",10400,11200),
            "observe one subsequent response on another node");
        success.Stall("first",20000,19300);
        check(!success.Success("second",20100,31000), "unrelated late response is not a recovery");

        check(VideoStart.WithSetupAllowance(1100, 1100) == 1100 &&
            VideoStart.WithSetupAllowance(1100, 4500) == 2200 &&
            VideoStart.WithSetupAllowance(3900, 4500) == 3900,
            "do not collapse a long preconnect to 1100 ms or shorten a genuinely slow handshake");
        var chain = new VideoStart();
        check(chain.Send(1300) && chain.Receive(16000) == (true,false) && !chain.Done,
            "certificate chain is not a media reply");
        for (int i=0; i<16; i++)
            check(chain.Send(600) && chain.Receive(1000) == (true,false) && !chain.Done,
                "separate control responses do not accumulate into media");
        check(chain.Send(1024) && chain.Receive(512) == (true,false) &&
            chain.Receive(11776) == (false,true) && chain.Done, "fragmented substantial reply");
        check(chain.Receive(20000) == (false,false) && chain.Send(1024) &&
            chain.Receive(16000) == (true,true), "one large response per request, including reuse");

        byte[] record = new byte[4101];
        record[0]=23; record[1]=3; record[2]=3; record[3]=16;
        var split = new VideoRecordProgress();
        check(!split.Feed([22,3,3,0,1,1,23,3]) && split.Feed(record.AsSpan(2,62)) &&
            !split.Feed(record.AsSpan(64)), "split header and body tracked across reads");
        check(!split.Feed(record) && !split.Feed([23,3,3,0,1,10]), "whole records cannot time out");
        var invalid = new VideoRecordProgress();
        check(!invalid.Feed([23,3,3,255,255]) && !invalid.Feed(record.AsSpan(0,200)),
            "invalid framing disables inference for this tunnel");
        var startup = new VideoStart();
        startup.Send(1800);
        startup.Receive(3500);
        check(startup.Send(512) && startup.Receive(300, true) == (false,false) &&
            startup.WaitingForBody && startup.Expire(),"incomplete first response can time out after an initial chunk");
        var healthy = new VideoStart();
        healthy.Send(1800);
        healthy.Receive(3500);
        check(healthy.Send(512) && healthy.Receive(300,true) == (false,false) &&
            healthy.Receive(3801,false) == (true,false) && !healthy.Expire(),
            "finishing a record disarms the partial transfer timeout");
        check(healthy.Send(1024) && healthy.Receive(13000,true) == (true,true) &&
            healthy.Send(1024) && healthy.Receive(200,true) == (true,false) && !healthy.Expire(),
            "partial record guard does not cut a proven media stream");
        check(healthy.Send(512) && healthy.Receive(64,false) == (true,false) && !healthy.Expire(),
            "completed tiny control reply stays safe");
        var afterHeaders = new VideoStart();
        afterHeaders.Send(1800);
        afterHeaders.Receive(3500);
        check(afterHeaders.Send(512) && afterHeaders.Receive(180) == (true,false) &&
            !afterHeaders.Waiting && afterHeaders.Receive(80,true) == (false,false) &&
            afterHeaders.WaitingForBody, "a partial body after complete short records re-arms the guard");
        check(afterHeaders.Receive(4021,false) == (true,false) && !afterHeaders.Expire(),
            "completing that body ends timeout tracking again");
        check(afterHeaders.Receive(80,true) == (false,false) && afterHeaders.Expire(),
            "a later truncated record still has a deadline before bulk transfer");
        var speculative = new VideoStart();
        speculative.Send(1600);
        speculative.Receive(205);
        speculative.Receive(80,true);
        check(!speculative.Waiting, "partial records before any request never time out as a response");
        RepeatAdmission(check);
    }

    private static void RepeatAdmission(Action<bool,string> check)
    {
        static VideoHealth Pair()
        {
            var h = new VideoHealth();
            h.Stall("a",10000,8700);
            h.Decide("b",14000,10040);
            return h;
        }
        var health = Pair();
        int admitted = 0;
        Parallel.For(0, 40, i =>
        {
            if (!health.Skip(i % 2 == 0 ? "A" : "b", 14001, out var trial) && trial)
                Interlocked.Increment(ref admitted);
        });
        check(admitted == 1, "one browser reconnect across two origins after both have failed");
        health = Pair();
        health.Decide("late",13999,11000,true);
        check(health.Skip("a",13999) && health.Skip("b",14002) && !health.Skip("a",14003,out var fresh) && fresh &&
            health.Skip("a",14005), "a delayed task cannot erase newer state or consume a future admission");
        health = Pair();
        check(!health.Skip("a",14001,out var priorA) && priorA && health.Decide("c",15550,14020,true).Close &&
            health.Skip("c",15551) && !health.Skip("b",15552,out var nextB) && nextB,
            "after A -> B -> C, retries prefer the older B over newly failed C");
        health = Pair();
        check(!health.Skip("a",14001,out var trialA) && trialA &&
            health.Decide("a",15501,14001,true,trialA).Close && health.Skip("b",15502) &&
            health.Skip("a",15502), "a failed trial cannot create a reverse pair after the first cooldown expires");
        {
            const string host = "a";
            health = Pair();
            check(health.Skip("b",14000) && !health.Skip(host, 14001, out var allowed) && allowed,
                "browser reconnect to the failed fallback cannot consume the player's one retry");
            health.Success(host, 14002, 14005);
            check(health.Skip(host,14010), "a reply on another socket cannot release the trial's host");
            health.Success(host, 14020, 14080, 14001);
            check(!health.Skip(host,14081, out var again) && !again, "a real response immediately reopens the host");
        }
        health = Pair();
        check(!health.Skip("a", 14500, out var expired) && !expired && health.Skip("b",14501),
            "regular expiry must not also release the other host");
        health = Pair();
        health.Success("c", 14003, 14010);
        check(health.Skip("a",14011) && health.Skip("b",14011), "a working third host cancels the trial");
        health = new VideoHealth();
        health.Stall("a",10000,9100);
        health.Stall("b",10100,9200);
        check(health.Skip("a",10101) && health.Skip("b",10101), "parallel failures cannot open an unrelated trial");
        health=Pair();
        health.Reset();
        check(!health.Skip("b",14001,out var old) && !old, "reset forgets both outstanding trial and cooldown");
    }

    internal static async Task SampleAsync(Action<bool,string> check)
    {
        const string cdn = "rr1---sn-a.googlevideo.com";
        const string other = "rr2---sn-b.googlevideo.com";
        var address = System.Net.IPAddress.Parse("142.250.1.1");
        var sample = new VideoStallSample();
        sample.Observe(cdn, address, 1000);
        sample.Observe(other, address, 1005, 800);
        check(sample.Recent(1010) == null, "one delay has no impact on the benchmark");
        sample.Observe("example.org", address, 2000);
        sample.Observe(cdn, System.Net.IPAddress.Loopback, 2050);
        check(sample.Recent(2100) == null, "unrelated and private hosts never seed a video test");
        sample.Observe(other, address.MapToIPv6(), 2200);
        var endpoint = sample.Recent(2220);
        check(endpoint != null && endpoint.Address.Equals(address) && endpoint.Host == other, "two recent stalls on public media nodes");
        sample.Delivered(other,2199);
        check(sample.Recent(2300) == endpoint, "older socket does not erase the more recent incident");
        var good = await StrategyTester.ValidateVideoAsync(endpoint, default, (_,_) => Task.FromResult(new[]{address}));
        check(good != null && good == endpoint, "confirmed edge endpoint is reused for this benchmark");
        check(await StrategyTester.ValidateVideoAsync(endpoint, default, (_,_) =>
            Task.FromResult(new[]{System.Net.IPAddress.Loopback})) == null, "never reuse a changed DNS answer");
        sample.Delivered(other,2400);
        check(sample.Recent(2450) == null, "later successful request clears the recent failure");
        sample.Observe(cdn,address,2500);
        sample.Observe(other,address,3000);
        check(sample.Recent(123000) == null, "stale video endpoints do not influence later tests");
        var ok = new ProbeResult("YT",true,30);
        var warning = StrategyTester.WithVideoResult(ok,false);
        var failure = new ProbeResult("YT",false,0,"original error");
        check(warning.Success && warning.Unstable && warning.HttpRatioBeforeTlsWarning == "2/2" &&
            StrategyTester.WithVideoResult(ok,true) == ok && StrategyTester.WithVideoResult(failure,false) == failure,
            "CDN failure affects rank without discarding successful HTTPS evidence or a failure reason");
        var items = StrategyStore.Load();
        var plan = StrategyTester.PlanFor([new(items.First(s=>s.ShortCode=="V1"),false,[warning]),
            new(items.First(s=>s.ShortCode=="V2"),false,[ok with { LatencyMs = 80 }])]);
        check(plan?.Youtube == "V2", "Adaptive prefers the working edge over faster HTML");
    }
}
