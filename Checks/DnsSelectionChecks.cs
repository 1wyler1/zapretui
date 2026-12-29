using System.Net;
using ZapretUI.Services;

internal static class DnsSelectionChecks
{
    // All DNS, adapter and broker responses are fixtures. No Windows settings are read or written.
    internal static void Run(Action<bool, string> check)
    {
        var choice = new DnsSelection();
        var cloudflare = DnsCatalog.Find("cloudflare")!;
        var google = DnsCatalog.Find("google")!;
        var best = new DnsScore(google, DnsBenchmark.Attempts, DnsBenchmark.Hosts.Count, 5, 12, false, []);
        var incomplete = best with { Provider = cloudflare, Replies = 1 };
        check(choice.Current(incomplete) == null && choice.Current(best) == google, "only complete scores recommended");
        foreach (var preset in DnsCatalog.All)
        {
            choice.Pick(preset, false);
            check(choice.Current(null) == preset && choice.Current(best) == preset &&
                DnsSelection.CanApply(DnsState.Idle, null, preset), "manual DNS without ranking " + preset.Id);
        }
        choice.Pick(cloudflare, false);
        check(choice.Current(DnsBenchmark.Best([incomplete, best])) == cloudflare,
            "a faster or more reliable server cannot replace Cloudflare");
        check(cloudflare.Address(false) == "1.0.0.1" && cloudflare.Address(true) == "1.1.1.1",
            "Cloudflare UDP and DoH addresses");
        foreach (bool encrypted in new[] { false, true })
        {
            choice.Edit(cloudflare.Address(encrypted), encrypted);
            check(choice.Input == cloudflare, "typed Cloudflare address selects the matching preset");
        }
        choice.Edit(" 192.168.1.1 ", true);
        var custom = choice.Input!;
        choice.Pick(custom, true);
        check(custom.Custom && !custom.UseHttps(true) && choice.Current(best) == custom,
            "explicit custom DNS wins before and after the benchmark");
        foreach (var bad in new[] { "", "127.0.0.1", "192.168.1", "8.8.8.8:53", "https://example.org", "0.0.0.0" })
        {
            choice.Edit(bad, true);
            check(choice.Input == null && choice.Current(best) == null, "invalid custom DNS cannot apply a stale choice");
        }
        choice.Pick(cloudflare, false);
        check(choice.Current(best) == cloudflare, "invalid input does not lock the presets");
        check(DnsSelection.CanApply(DnsState.Active, google, cloudflare) &&
            !DnsSelection.CanApply(DnsState.Active, google, google) &&
            !DnsSelection.CanApply(DnsState.Active, null, cloudflare) &&
            !DnsSelection.CanApply(DnsState.RestorePending, google, cloudflare) &&
            !DnsSelection.CanApply(DnsState.PreviousAdapter, google, cloudflare) &&
            !DnsSelection.CanApply(DnsState.Unsupported, null, cloudflare), "active and pending DNS guards");

        Task<IPAddress[]> Answer(string _, CancellationToken token) => Task.FromResult(new[] { IPAddress.Parse("9.9.9.9") });
        Task<IPAddress[]> Empty(string _, CancellationToken token) => Task.FromResult(Array.Empty<IPAddress>());
        var partial = DnsCheck.CheckSitesAsync((host, ct) => host == "www.youtube.com" ? Empty(host, ct) : Answer(host, ct),
            Answer, default).GetAwaiter().GetResult();
        check(partial == DnsReachability.Partial, "YouTube alone cannot veto a working resolver");
        check(DnsCheck.CheckSitesAsync((host, ct) => host == "example.com" ? Answer(host, ct) : Empty(host, ct),
            Answer, default).GetAwaiter().GetResult() == DnsReachability.Partial, "neutral DNS success prevents an incorrect rollback");
        check(DnsCheck.CheckSitesAsync((host, ct) => host == "example.com" ? Empty(host, ct) : Answer(host, ct),
            Answer, default).GetAwaiter().GetResult() == DnsReachability.Ready, "neutral DNS never downgrades a healthy result");
        check(DnsCheck.CheckSitesAsync(Empty, Answer, default).GetAwaiter().GetResult() == DnsReachability.None,
            "a Windows cache hit alone cannot authorize an unreachable resolver");
        check(DnsCheck.CheckSitesAsync(Answer, Empty, default).GetAwaiter().GetResult() == DnsReachability.None,
            "Windows DNS must also resolve names");

        var nic = Guid.NewGuid();
        var writes = new List<string>();
        DnsProvider? current = null;
        bool pending = false, pipeFailure = false;
        (DnsState, DnsProvider?) Send(Operation op, Guid adapter, DnsProvider? provider)
        {
            if (op == Operation.DnsRestore)
            {
                writes.Add("restore");
                if (pending) return (DnsState.RestorePending, current);
                current = null;
            }
            if (op == Operation.DnsEnable)
            {
                check(adapter == nic && current == null && provider != null, "no stacked DNS leases");
                writes.Add(provider!.Id);
                current = provider;
                if (pipeFailure) return (DnsState.Failed, null);
            }
            return (current == null ? DnsState.Idle : DnsState.Active, current);
        }
        DnsChange Apply(DnsProvider? next, DnsProvider? previous, Func<DnsProvider, DnsReachability> result,
            Guid? route = null)
        {
            writes.Clear();
            return DnsChange.ApplyAsync(next, previous, nic, Send, _ => route ?? nic,
                (server, _) => Task.FromResult(result(server)), default).GetAwaiter().GetResult();
        }
        var active = Apply(cloudflare, null, _ => partial);
        check(active.State == DnsState.Active && current == cloudflare && active.Notice == DnsNotice.Partial &&
            writes.SequenceEqual(["cloudflare"]), "manual Cloudflare activation with partial warning");
        var wrongRoute = Apply(google, cloudflare, _ => DnsReachability.Ready, Guid.NewGuid());
        check(wrongRoute.Notice == DnsNotice.Conflict && writes.Count == 0 && current == cloudflare,
            "route change keeps current DNS");
        var stale = Apply(custom, google, _ => DnsReachability.Ready);
        check(stale.Notice == DnsNotice.Conflict && writes.Count == 0, "foreign DNS preserved before switch");
        pending = true;
        var pendingChange = Apply(custom, cloudflare, _ => DnsReachability.Ready);
        check(pendingChange.State == DnsState.RestorePending && writes.SequenceEqual(["restore"]),
            "failed restore blocks the new DNS");
        pending = false;
        var failedSwitch = Apply(custom, cloudflare, p => p == custom ? DnsReachability.None : DnsReachability.Ready);
        check(failedSwitch.Notice == DnsNotice.PreviousActive && current == cloudflare &&
            writes.SequenceEqual(["restore", custom.Id, "restore", cloudflare.Id]), "return to previous working DNS");
        var failedBoth = Apply(google, cloudflare, _ => DnsReachability.None);
        check(failedBoth.Notice == DnsNotice.WindowsRestored && current == null &&
            writes.SequenceEqual(["restore", google.Id, "restore", cloudflare.Id, "restore"]), "both failed, restore Windows DNS");
        pipeFailure = true;
        var reconciled = Apply(custom, null, _ => DnsReachability.Ready);
        check(reconciled.Provider == custom && current == custom, "status recovers a successful write after pipe failure");
        pipeFailure = false;
        var external = Apply(google, custom, _ => { current = cloudflare; return DnsReachability.None; });
        check(external.Notice == DnsNotice.Conflict && current == cloudflare &&
            writes.SequenceEqual(["restore", google.Id]), "foreign DNS preserved after switch");
        var staleRestore = Apply(null, google, _ => throw new InvalidOperationException());
        check(staleRestore.Notice == DnsNotice.Conflict && current == cloudflare && writes.Count == 0,
            "stale restore cannot undo another active DNS");
        var restored = Apply(null, cloudflare, _ => throw new InvalidOperationException());
        check(restored.State == DnsState.Idle && writes.SequenceEqual(["restore"]), "explicit restore cannot apply a selection");
    }
}
