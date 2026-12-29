using System.Net;
using System.Net.Sockets;

namespace ZapretUI.Services;

internal sealed record DnsAdvice(int Unstable, int Total, bool Fallback, bool Synthetic)
{
    // Count each standard profile once. A1, engine failures and HTTP throttling
    // are not evidence that Windows failed to resolve a service.
    internal bool Many => Total >= 3 && 2 * Unstable >= Total;
    internal bool Suggest => (Many || Fallback) && !Synthetic;

    internal static DnsAdvice Evaluate(IEnumerable<StrategyTestResult> rows, bool fallback, bool synthetic)
    {
        int total = 0, unstable = 0;
        foreach (var row in rows)
        {
            if (row.EngineCrashed || row.Strategy.IsPersonal || row.TotalCount != StrategyTester.TargetCount)
                continue;
            var probes = row.Probes.Where(p => p.Error?.Contains("HTTP 429", StringComparison.Ordinal) != true).ToArray();
            if (probes.Length == 0) continue;
            total++;
            if (probes.Any(p => !p.Success || p.Unstable)) unstable++;
        }
        return new(unstable, total, fallback, synthetic);
    }
}

internal enum DnsReachability { None, Partial, Ready }

internal enum DnsNotice { None, Partial, WindowsRestored, PreviousActive, Conflict }

internal readonly record struct DnsChange(DnsState State, DnsProvider? Provider = null, DnsNotice Notice = DnsNotice.None)
{
    // The service owns the backup. Finish a lease before starting another, so
    // closing the application always returns to the original Windows settings.
    internal static async Task<DnsChange> ApplyAsync(DnsProvider? target, DnsProvider? previous, Guid adapter,
        Func<Operation, Guid, DnsProvider?, (DnsState State, DnsProvider? Provider)> send,
        Func<DnsProvider, Guid> route, Func<DnsProvider, CancellationToken, Task<DnsReachability>> probe,
        CancellationToken token)
    {
        DnsChange Read()
        {
            var status = send(Operation.DnsStatus, default, null);
            return new(status.State, status.Provider);
        }

        DnsChange Write(DnsProvider? provider)
        {
            var reply = provider == null ? send(Operation.DnsRestore, default, null)
                : send(Operation.DnsEnable, adapter, provider);
            if (reply.State != DnsState.Failed) return new(reply.State, reply.Provider);
            // The pipe can fail after Windows has accepted the write.
            var current = Read();
            if (current.State is DnsState.Failed or DnsState.Unsupported) return new(DnsState.RestorePending);
            return current;
        }

        async Task<DnsChange> TryProvider(DnsProvider provider)
        {
            if (token.IsCancellationRequested || route(provider) != adapter) return new(DnsState.NoAdapter);
            var applied = Write(provider);
            if (applied.State != DnsState.Active) return applied;
            if (applied.Provider != provider) return applied with { Notice = DnsNotice.Conflict };
            DnsReachability result;
            try { result = await probe(provider, token).ConfigureAwait(false); }
            catch { result = DnsReachability.None; }
            var live = Read();
            if (live.State is DnsState.Failed or DnsState.Unsupported) return new(DnsState.RestorePending);
            if (live.State != DnsState.Active || live.Provider != provider)
                return live with { Notice = DnsNotice.Conflict };
            if (result == DnsReachability.None || token.IsCancellationRequested || route(provider) != adapter)
                return Restore();
            return live with { Notice = result == DnsReachability.Partial ? DnsNotice.Partial : DnsNotice.None };
        }

        DnsChange Restore()
        {
            var restored = Write(null);
            return restored.State is DnsState.Active or DnsState.Unsupported
                ? new(DnsState.RestorePending, restored.Provider) : restored;
        }

        var original = Read();
        if (target == null)
        {
            // A stale Restore button must not unwind another active selection.
            if (original.State == DnsState.Active && original.Provider != previous)
                return original with { Notice = DnsNotice.Conflict };
            if (original.State is DnsState.Failed or DnsState.Unsupported) return new(DnsState.RestorePending);
            return original.State is DnsState.Idle or DnsState.Changed ? original : Restore();
        }
        if ((original.State is DnsState.Failed or DnsState.Unsupported) && previous != null)
            return new(DnsState.RestorePending);
        if (original.State != (previous == null ? DnsState.Idle : DnsState.Active) || original.Provider != previous)
            return original with { Notice = DnsNotice.Conflict };
        if (target == previous) return original;
        if (adapter == Guid.Empty || route(target) != adapter || (previous != null && route(previous) != adapter))
            return original with { Notice = DnsNotice.Conflict };
        token.ThrowIfCancellationRequested();
        if (previous != null)
        {
            var restored = Restore();
            if (restored.State != DnsState.Idle) return restored;
        }
        var next = await TryProvider(target).ConfigureAwait(false);
        if (next.State != DnsState.Idle || next.Notice == DnsNotice.Conflict) return next;
        if (previous == null || token.IsCancellationRequested)
            return next with { Notice = DnsNotice.WindowsRestored };
        var fallback = await TryProvider(previous).ConfigureAwait(false);
        if (fallback.State == DnsState.Active && fallback.Provider == previous)
            return fallback with { Notice = DnsNotice.PreviousActive };
        return fallback.State == DnsState.Idle && fallback.Notice != DnsNotice.Conflict
            ? fallback with { Notice = DnsNotice.WindowsRestored } : fallback;
    }
}

internal static class DnsCheck
{
    private const string Target = "www.youtube.com";
    internal static bool Valid(IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetwork && VideoRelay.PublicAddress(ip) &&
        !StrategyTester.IsSyntheticAddress(ip);

    // Test the selected resolver itself as well as Windows. A cached reply from
    // Windows alone must not make an unreachable resolver look healthy.
    internal static async Task<DnsReachability> ProbeAsync(DnsProvider provider, CancellationToken token)
    {
        using var client = new DnsProbeClient(provider, DnsAdapter.Encrypted);
        using var system = new DnsProbeClient(null, false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(5600);
        return await CheckSitesAsync(client.QueryAsync, system.QueryAsync, limit.Token).ConfigureAwait(false);
    }

    internal static async Task<DnsReachability> CheckSitesAsync(
        Func<string, CancellationToken, Task<IPAddress[]>> direct,
        Func<string, CancellationToken, Task<IPAddress[]>> system, CancellationToken token)
    {
        static bool Good(IPAddress[] ips) => ips.Length > 0 && ips.All(Valid);
        async Task<bool> Check(string host)
        {
            for (int attempt = 0; attempt < 2 && !token.IsCancellationRequested; attempt++)
            {
                using var pass = CancellationTokenSource.CreateLinkedTokenSource(token);
                pass.CancelAfter(1750);
                try
                {
                    if (attempt > 0) await Task.Delay(250, pass.Token).ConfigureAwait(false);
                    var replies = await Task.WhenAll(direct(host, pass.Token), system(host, pass.Token)).ConfigureAwait(false);
                    if (!pass.IsCancellationRequested && replies.All(Good)) return true;
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or System.Net.Http.HttpRequestException) { }
            }
            return false;
        }
        var answers = await Task.WhenAll(Check(Target), Check("discord.com"), Check("x.com")).ConfigureAwait(false);
        if (answers.All(ok => ok)) return DnsReachability.Ready;
        // All three services may be filtered together. A neutral DNS lookup
        // distinguishes this from a total outage without fetching a web page.
        if (answers.Any(ok => ok) || await Check("example.com").ConfigureAwait(false))
            return DnsReachability.Partial;
        return DnsReachability.None;
    }

    internal static async Task<bool> VerifySystemAsync(CancellationToken token, string[]? missed = null,
        Func<string,CancellationToken,Task<IPAddress[]>>? resolve = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(4000);
        resolve ??= static (host, ct) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);
        var hosts = DnsBenchmark.Hosts.Where(h => h == Target || missed?.Contains(h) == true);

        async Task<bool> Verify(string host)
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    await Task.Delay(i == 0 ? 200 : 550, limit.Token).ConfigureAwait(false);
                    var addresses = await resolve(host, limit.Token).ConfigureAwait(false);
                    if (!limit.IsCancellationRequested && addresses.Length > 0 && addresses.All(Valid)) return true;
                }
                catch (SocketException) { }
                catch (OperationCanceledException) { return false; }
            }
            return false;
        }
        return (await Task.WhenAll(hosts.Select(Verify)).ConfigureAwait(false)).All(ok => ok);
    }
}
