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

internal static class DnsCheck
{
    private const string Target = "www.youtube.com";
    internal static bool Valid(IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetwork && VideoRelay.PublicAddress(ip) &&
        !StrategyTester.IsSyntheticAddress(ip);

    internal static async Task<bool> AvailableAsync(DnsProvider provider, bool encrypted, CancellationToken token)
    {
        using var client = new DnsProbeClient(provider, encrypted);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(3000);
        var addresses = await client.QueryAsync(Target, limit.Token).ConfigureAwait(false);
        return addresses.Length != 0 && addresses.All(Valid);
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
