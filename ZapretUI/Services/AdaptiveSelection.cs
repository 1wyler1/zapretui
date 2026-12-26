namespace ZapretUI.Services;

internal sealed record AdaptiveSelection(StrategyTestResult? Verified, string Reason)
{
    // Only an explicit request for Adaptive gets a second pass. The regular benchmark
    // keeps its existing duration. Never merge measurements from different plans.
    internal static async Task<AdaptiveSelection> VerifyAsync(
        IReadOnlyList<StrategyTestResult> results, bool retry,
        Func<StrategyItem, bool, CancellationToken, Task<StrategyTestResult>> measure,
        Action<string> log, CancellationToken ct)
    {
        var standard = results.Where(r => !r.Strategy.IsPersonal).ToArray();
        var items = standard.Select(r => r.Strategy).ToArray();
        ct.ThrowIfCancellationRequested();
        if (StrategyTester.PickBest(standard) is not { } baseline ||
            StrategyStore.Restore(StrategyTester.PlanFor(standard), items) is not { } candidate)
            return new(null, UiText.Get("Нет подходящей базовой стратегии."));

        for (int pass = 0; ; pass++)
        {
            ct.ThrowIfCancellationRequested();
            log("[Adaptive] " + candidate.Description);
            var check = await measure(candidate, pass == 1, ct);
            ct.ThrowIfCancellationRequested();
            if (StrategyTester.PreservesCoverage(check, baseline))
            {
                log(UiText.Format($"[Adaptive] Подтверждено {check.PassedCount}/{check.TotalCount}, {check.AvgLatencyMs} мс."));
                return new(check, "");
            }

            var losses = StrategyTester.Regressions(check, baseline).ToArray();
            string reason = check.EngineCrashed ? UiText.Get("Движок не запустился (смотрите журнал)") :
                string.Join(" · ", losses.Select(p => Describe(check, p.ShortName)));
            if (reason.Length == 0) reason = UiText.Get("Нет ответа от основных сервисов.");
            log(UiText.Format($"[Adaptive] Проверка {pass + 1}. Профиль уступает {baseline.Strategy.ShortCode}. {reason}"));
            if (!retry || pass != 0 || check.EngineCrashed ||
                check.Probes.Any(p => p.Error?.StartsWith("HTTP 429", StringComparison.Ordinal) == true))
                return new(null, reason);

            var next = Repair(candidate, baseline, losses, standard, items);
            log(next == candidate
                ? UiText.Get("[Adaptive] Других проверенных правил нет. Повторяю проверку профиля.")
                : UiText.Get("[Adaptive] Заменяю проблемные правила и проверяю весь профиль ещё раз."));
            candidate = next;
        }
    }

    private static string Describe(StrategyTestResult check, string key)
    {
        var probe = check.Probes.FirstOrDefault(p => p.ShortName == key);
        string label = key == "YT-Img" ? UiText.Get("Превью YouTube") :
            ServiceStatus.FromProbe(probe ?? new ProbeResult(key, false, 0)).Label;
        if (probe is not { Success:true }) return label + " — " + (probe?.Error ?? UiText.Get("нет ответа"));
        if (probe.HttpRatioBeforeTlsWarning is { } ratio) return $"{label} · HTTP {ratio} · {probe.Error}";
        if (probe.ThreeSucceeded) return label + " — " + (probe.Error ?? UiText.Get("Нестабильный отклик"));
        string count = probe.TwoOfThree ? UiText.Get("2 из 3") : UiText.Get("1 из 2");
        return label + UiText.Format($" · {count} попыток. {probe.Error}");
    }

    private static StrategyItem Repair(StrategyItem current, StrategyTestResult baseline,
        ProbeResult[] losses, StrategyTestResult[] results, StrategyItem[] items)
    {
        foreach (var target in losses)
        {
            // Prefer the reference profile that actually worked on this network.
            // Different strategy IDs can compile to identical rules for one service.
            var donors = results.Where(r => !r.EngineCrashed)
                .SelectMany(r => r.Probes.Where(p => p.ShortName == target.ShortName &&
                    p.Success && p.StabilityRank <= target.StabilityRank)
                    .Select(p => (Source:r.Strategy, Probe:p)))
                .OrderBy(t => t.Probe.StabilityRank)
                .ThenByDescending(t => t.Source == baseline.Strategy)
                .ThenBy(t => t.Probe.LatencyMs);
            foreach (var donor in donors)
            {
                string code = donor.Source.ShortCode;
                var plan = current.Plan!;
                var replacement = target.ShortName switch
                {
                    "YT" => plan with { Youtube = code },
                    "YT-Img" => plan with { Preview = code },
                    "Discord" => plan with { Discord = code },
                    "DC-CDN" => plan with { Cdn = code },
                    "X" => plan with { X = code },
                    _ => plan
                };
                if (replacement == plan || StrategyStore.Restore(replacement, items) is not { } revised ||
                    current.Args.SequenceEqual(revised.Args)) continue;
                current = revised;
                break;
            }
        }
        return current;
    }

    internal static string FallbackText(StrategyItem active,string reason) =>
        UiText.Format($"Вместо Adaptive включена {active.LogName}. {reason}");
}
