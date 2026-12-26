using ZapretUI.Services;

internal static class AdaptiveChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var saved = UiText.English;
        UiText.SetLanguage("ru");
        try { await Verify(check); }
        finally { UiText.SetLanguage(saved ? "en" : "ru"); }
    }

    private static async Task Verify(Action<bool, string> check)
    {
        var items = StrategyStore.Load();
        // V3 wins overall. Independent service winners match the reported profile.
        static int Latency(string code, string service) => (code, service) switch
        {
            ("S1", "YT") => 115,
            ("L3", "YT-Img") => 90,
            ("V2", "Discord" or "DC-CDN") => 78,
            ("M1", "X") => 112,
            ("V3", _) => 141,
            _ => 410
        };
        static StrategyTestResult Good(StrategyItem item) =>
            new(item, false, StrategyTester.TransferTargets.Select(t =>
                new ProbeResult(t.ShortName, true, Latency(item.ShortCode, t.ShortName))).ToList());
        static StrategyTestResult With(StrategyItem item, params ProbeResult[] changes)
        {
            var result = Good(item);
            return result with { Probes = result.Probes.Select(p =>
                changes.FirstOrDefault(q => q.ShortName == p.ShortName) ?? p).ToList() };
        }
        var results = items.Select(Good).ToList();
        var best = StrategyTester.PickBest(results)!;
        var plan = new AdaptivePlan("V3", "S1", "L3", "V2", "M1", "V2");
        var preview = new ProbeResult("YT-Img", true, 111, "HTTP 200, загрузка не завершилась за 3501 мс", true);
        var page = new ProbeResult("YT", false, 0, "timeout");
        var log = new List<string>();
        var calls = new List<StrategyItem>();
        Task<AdaptiveSelection> Run(Func<StrategyItem, bool, StrategyTestResult> simulate,
            bool retry = true, IReadOnlyList<StrategyTestResult>? input = null, CancellationToken ct = default)
        {
            calls.Clear();
            log.Clear();
            return AdaptiveSelection.VerifyAsync(input ?? results, retry, (item, second, token) =>
            {
                check(item.IsPersonal && token == ct && calls.Count == (second ? 1 : 0), "A1 pass and cancellation token");
                calls.Add(item);
                return Task.FromResult(simulate(item, second));
            }, log.Add, ct);
        }

        var hit = await Run((item, _) => Good(item));
        check(calls.Count == 1 && hit.Verified?.Strategy.Plan == plan && hit.Reason == "", "first A1 accepted");
        var repaired = await Run((item, second) => second ? Good(item) : With(item, preview));
        check(calls.Count == 2 && calls[0].Plan == plan && calls[1].Plan == (plan with { Preview = "V3" }),
            "replace only failed preview with stable reference rules");
        check(repaired.Verified?.Strategy == calls[1] && repaired.Verified.StableCount == 5 &&
              !calls[0].Args.SequenceEqual(calls[1].Args), "only fresh complete result is accepted");
        check(log.Any(l => l.Contains("3501") && l.Contains("Превью YouTube")), "preview timeout logged");
        var missed = await Run((item, second) => With(item, second ? page : preview));
        var notice = AdaptiveSelection.FallbackText(best.Strategy, missed.Reason);
        check(calls.Count == 2 && missed.Verified == null && notice.Contains("V3") &&
              notice.Contains("YouTube") && notice.Contains("timeout") && !notice.Contains("3501"),
              "second failure cannot borrow first pass successes and names the actual fallback");
        check(StrategyTester.PickBest(results) == best && results.All(r => !r.Strategy.IsPersonal),
            "original ranking and candidates unaffected");
        var multiple = await Run((item, second) => second ? Good(item) : With(item, preview, page));
        check(multiple.Verified?.Strategy.Plan == (plan with { Youtube = "V3", Preview = "V3" }),
            "fix simultaneous page and preview regressions in one retry");

        var stableFour = results.Select(r => With(r.Strategy, r.Probes[4] with { Unstable = true, Error = "timeout" })).ToList();
        var equal = await Run((item, _) => With(item, new ProbeResult("X", true, 180, "timeout", true)), input: stableFour);
        check(calls.Count == 1 && equal.Verified?.StableCount == 4, "accept stability equal to reference without retry");
        var scoreItem = equal.Verified!.Strategy;
        scoreItem.Services = equal.Verified.Probes.Select(ServiceStatus.FromProbe).ToArray();
        check(scoreItem.ScoreHint == "Доступно 5/5 · стабильно 4/5", "distinguish availability from stable probes");
        scoreItem.ResetTestState();
        check(scoreItem.ScoreHint == null, "clear score tooltip on new run");

        var tlsOk = new ProbeResult("YT", true, 55);
        var flaky = tlsOk with { Unstable = true, Error = "TLS timeout" };
        var jitter = new ProbeResult("YT", true, 130, "jitter", true) { ThreeSucceeded = true };
        var tlsAndJitter = StrategyTester.CombineWithTls(jitter, ("TLS", tlsOk), ("googlevideo.com TLS", flaky));
        check(tlsAndJitter.StabilityRank == 3 && tlsAndJitter.HttpRatio == "3/3" &&
              tlsAndJitter.Error!.Contains("jitter") && tlsAndJitter.Error.Contains("googlevideo.com TLS"),
            "partial TLS response outranks HTTP jitter and preserves both reasons");
        var tlsAndPartial = StrategyTester.CombineWithTls(
            new ProbeResult("YT", true, 120, "HTTP 429", true, true), ("TLS", flaky));
        check(tlsAndPartial.StabilityRank == 3 && tlsAndPartial.HttpRatio == "2/3" &&
              tlsAndPartial.Error!.StartsWith("HTTP 429"), "TLS warning preserves partial HTTP result and rate limit");
        var tlsOnly = StrategyTester.CombineWithTls(tlsOk, ("TLS", flaky));
        check(ServiceStatus.FromProbe(tlsOnly).Hint.Contains("HTTP 2/2") &&
              !ServiceStatus.FromProbe(tlsOnly).Hint.Contains("1 из 2"), "TLS-only instability never invents a lost HTTP reply");
        var warning = await Run((item, _) => With(item, tlsAndJitter), input: [With(best.Strategy, jitter)]);
        check(warning.Verified == null && calls.Count == 2 && warning.Reason.Contains("HTTP 3/3") &&
              warning.Reason.Contains("googlevideo.com TLS"), "mixed jitter and TLS regression rejects A1");
        var ordinary = await Run((item, _) => With(item, preview), retry: false);
        check(calls.Count == 1 && ordinary.Verified == null, "ordinary benchmark remains one pass");
        var repeated = await Run((item, _) => With(item, preview), input: [best]);
        check(calls.Count == 2 && calls[0].Plan == calls[1].Plan && repeated.Verified == null,
            "no alternative still allows one fresh recheck");
        var limit = await Run((item, _) => With(item, page with { Error = "HTTP 429 (TooManyRequests)" }));
        check(calls.Count == 1 && limit.Verified == null && limit.Reason.Contains("429"), "respect server rate limit");
        var crash = await Run((item, _) => Good(item) with { EngineCrashed = true });
        check(calls.Count == 1 && crash.Verified == null && crash.Reason.Length > 0, "engine failure rejects A1");
        var empty = await Run((item, _) => Good(item), input: []);
        check(calls.Count == 0 && empty.Verified == null, "no profile without viable base");
        using var cancel = new CancellationTokenSource();
        try
        {
            await Run((item, _) => { cancel.Cancel(); return With(item, preview); }, ct: cancel.Token);
            check(false, "cancelled A1 returned a result");
        }
        catch (OperationCanceledException) { check(calls.Count == 1, "cancelled A1 never starts another pass"); }

        using var secondCancel = new CancellationTokenSource();
        try
        {
            await Run((item, second) =>
            {
                if (second) secondCancel.Cancel();
                return second ? Good(item) : With(item, preview);
            }, ct: secondCancel.Token);
            check(false, "cancelled retry committed its result");
        }
        catch (OperationCanceledException) { check(calls.Count == 2, "cancelled retry never selects a fallback"); }

        UiText.SetLanguage("en");
        var english = await Run((item, _) => With(item, preview with { Error = "timeout" }));
        string en = AdaptiveSelection.FallbackText(best.Strategy, english.Reason);
        check(en.Contains("YouTube") && en.Contains("V3") && !en.Any(c => c is >= 'А' and <= 'я'),
            "localized Adaptive fallback");
    }
}
