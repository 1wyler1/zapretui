using System.Net;
using System.Net.Sockets;
using ZapretUI.Services;

internal static class VideoDnsChecks
{
    private const string Host = "rr1---sn-video.test";
    private static readonly IPAddress First = IPAddress.Parse("192.0.2.1");
    private static readonly IPAddress Second = IPAddress.Parse("192.0.2.2");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private static TaskCompletionSource<IPAddress[]> Pending() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task<IPAddress[]> NoFallback(string _, CancellationToken __) =>
        throw new InvalidOperationException("Unexpected fallback in synthetic video DNS check");

    private static async Task<bool> Canceled(Task task)
    {
        try { await task.WaitAsync(Limit); return false; }
        catch (OperationCanceledException) { return true; }
    }

    internal static async Task Run(Action<bool,string> check)
    {
        ProbeDns.ClearCache();
        try
        {
            await ParallelLookups(check);
            await SessionStop(check);
            await Retry(check);
            await Deadline(check);
            await NativeThenNegative(check);
            await SlowSystem(check);
            await StopDuringFallback(check);
            await NewGeneration(check);
        }
        finally { ProbeDns.ClearCache(); }
    }

    private static async Task ParallelLookups(Action<bool,string> check)
    {
        using var session = new CancellationTokenSource();
        using var leader = new CancellationTokenSource();
        using var follower = new CancellationTokenSource();
        var source = Pending();
        int calls = 0;
        CancellationToken shared = default;
        var dns = new VideoDns(session.Token, (host, token) =>
        {
            if (host != Host) return Task.FromResult(new[] { Second });
            ++calls;
            shared = token;
            return source.Task;
        }, NoFallback);

        var first = dns.ResolveAsync(Host, leader.Token);
        var second = dns.ResolveAsync(Host.ToUpperInvariant(), follower.Token);
        var others = Enumerable.Range(0, 32).Select(_ => dns.ResolveAsync(Host, default)).ToArray();
        var unrelated = await dns.ResolveAsync("rr2---sn-video.test", default).WaitAsync(Limit);
        check(calls == 1 && dns.SharedCount == 33 && unrelated.Single().Equals(Second),
            "video DNS shares one lookup per host, case-insensitive, without blocking other hosts");
        leader.Cancel();
        follower.Cancel();
        check(await Canceled(first) && await Canceled(second) && !shared.IsCancellationRequested,
            "canceling either video DNS caller leaves the shared operation running");
        source.SetResult([First]);
        var replies = await Task.WhenAll(others).WaitAsync(Limit);
        check(replies.All(r => r.Single().Equals(First)), "remaining video DNS callers receive the result");
        await dns.ResolveAsync(Host, default);
        check(calls == 2 && dns.SharedCount == 33, "video DNS never retains completed native results");
        check(await Canceled(dns.ResolveAsync(Host, leader.Token)) && calls == 2,
            "pre-canceled video DNS request starts no lookup");
    }

    private static async Task SessionStop(Action<bool,string> check)
    {
        using var stop = new CancellationTokenSource();
        var old = Pending();
        CancellationToken shared = default;
        var first = new VideoDns(stop.Token, (_, token) => { shared = token; return old.Task; }, NoFallback);
        var next = new VideoDns(default, (_, _) => Task.FromResult(new[] { Second }), NoFallback);
        var a = first.ResolveAsync(Host, default);
        var b = first.ResolveAsync(Host, default);
        stop.Cancel();
        check(await Canceled(a) && await Canceled(b) && shared.IsCancellationRequested &&
              await Canceled(first.ResolveAsync(Host, default)),
            "stopping a video relay cancels all its waiting DNS clients and prevents new requests");
        var fresh = await next.ResolveAsync(Host, default);
        check(fresh.Single().Equals(Second) && next.SharedCount == 0,
            "new video sessions cannot inherit in-flight work from the previous relay");
        old.SetResult([First]);
    }

    private static async Task Retry(Action<bool,string> check)
    {
        var pending = Pending();
        int calls = 0, fallbacks = 0;
        var dns = new VideoDns(default, (_, _) => ++calls == 1 ? pending.Task : Task.FromResult(new[] { Second }),
            (_, _) => { ++fallbacks; return Task.FromResult(Array.Empty<IPAddress>()); });
        var a = dns.ResolveAsync(Host, default);
        var b = dns.ResolveAsync(Host, default);
        pending.SetException(new SocketException((int)SocketError.HostNotFound));
        foreach (var task in new[] { a, b })
        {
            try { await task.WaitAsync(Limit); check(false, "expected video DNS failure"); }
            catch (SocketException e) { check(e.SocketErrorCode == SocketError.HostNotFound,
                "video DNS preserves the original error for every waiter"); }
        }
        var reply = await dns.ResolveAsync(Host, default);
        check(reply.Single().Equals(Second) && calls == 2 && fallbacks == 1 && dns.SharedCount == 1,
            "a failed video DNS operation is immediately retryable");
    }

    private static async Task Deadline(Action<bool,string> check)
    {
        int calls = 0;
        var blocked = Pending();
        CancellationToken deadline = default;
        var dns = new VideoDns(default, (_, token) =>
        {
            if (++calls != 1) return Task.FromResult(new[] { Second });
            deadline = token;
            return blocked.Task; // Simulates a resolver that ignores cancellation.
        }, NoFallback, timeoutMs: 100);
        var a = dns.ResolveAsync(Host, default);
        var b = dns.ResolveAsync(Host, default);
        check(await Canceled(a) && await Canceled(b) && deadline.IsCancellationRequested,
            "shared video DNS deadline releases clients even if the resolver ignores cancellation");
        var retry = await dns.ResolveAsync(Host, default).WaitAsync(Limit);
        check(calls == 2 && retry.Single().Equals(Second), "video DNS timeout does not block the next attempt");
        blocked.SetResult([First]);
    }

    private static async Task NativeThenNegative(Action<bool,string> check)
    {
        const string page = "www.youtube.com";
        int calls = 0, fallbacks = 0;
        var dns = new VideoDns(default, (_, _) =>
        {
            if (++calls == 2) throw new SocketException((int)SocketError.HostNotFound);
            return Task.FromResult(new[] { First });
        }, (_, _) => { ++fallbacks; return Task.FromResult(new[] { Second }); });
        var native = await dns.ResolveAsync(page, default).WaitAsync(Limit);
        var recovered = await dns.ResolveAsync(page, default).WaitAsync(Limit);
        var cached = await dns.ResolveAsync(page, default).WaitAsync(Limit);
        check(native.Single().Equals(First) && recovered.Single().Equals(Second) && cached.Single().Equals(Second)
              && calls == 2 && fallbacks == 1, "YouTube uses a positive fallback after a later native NXDOMAIN");
        ProbeDns.Current.Fallback[page] = (cached, Environment.TickCount64 - 1);
        var refreshed = await dns.ResolveAsync(page, default).WaitAsync(Limit);
        check(refreshed.Single().Equals(First) && calls == 3 && fallbacks == 1,
            "expired fallback permits the native resolver to recover");
        ProbeDns.ClearCache();
    }

    private static async Task SlowSystem(Action<bool,string> check)
    {
        var pending = Pending();
        int calls = 0, fallbacks = 0;
        CancellationToken native = default;
        var dns = new VideoDns(default, (_, token) =>
        {
            native = token;
            ++calls;
            return pending.Task; // This resolver ignores cancellation and fails after fallback has succeeded.
        }, (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            ++fallbacks;
            return Task.FromResult(new[] { Second });
        });
        var a = dns.ResolveAsync(Host, default);
        var b = dns.ResolveAsync(Host, default);
        var results = await Task.WhenAll(a, b).WaitAsync(Limit);
        check(native.IsCancellationRequested && calls == 1 && fallbacks == 1 &&
              results.All(result => result.Single().Equals(Second)),
            "a stalled native resolver leaves time for one shared fallback before the total deadline");
        pending.SetException(new SocketException((int)SocketError.HostNotFound));
        var cached = await dns.ResolveAsync(Host, default).WaitAsync(Limit);
        check(cached.Single().Equals(Second) && calls == 1 && fallbacks == 1,
            "late native failure cannot replace a positive fallback");
        ProbeDns.ClearCache();
    }

    private static async Task StopDuringFallback(Action<bool,string> check)
    {
        using var session = new CancellationTokenSource();
        var pending = Pending();
        CancellationToken reserve = default;
        var dns = new VideoDns(session.Token, (_, _) => Task.FromResult(Array.Empty<IPAddress>()),
            (_, token) => { reserve = token; return pending.Task; });
        var attempt = dns.ResolveAsync(Host, default);
        session.Cancel();
        check(await Canceled(attempt) && reserve.IsCancellationRequested,
            "session cancellation interrupts an in-flight fallback");
        pending.SetResult([Second]);
        var next = new VideoDns(default, (_, _) => Task.FromResult(new[] { First }), NoFallback);
        var reply = await next.ResolveAsync(Host, default).WaitAsync(Limit);
        check(reply.Single().Equals(First), "a canceled session cannot populate the fallback cache");
    }

    private static async Task NewGeneration(Action<bool,string> check)
    {
        var old = Pending();
        var fresh = Pending();
        int lookups = 0, fallbacks = 0;
        var dns = new VideoDns(default,
            (_, _) => { ++lookups; return Task.FromResult(new[] { IPAddress.Any }); },
            (_, _) => ++fallbacks == 1 ? old.Task : fresh.Task);
        var a = dns.ResolveAsync(Host, default);
        ProbeDns.ClearCache();
        var b = dns.ResolveAsync(Host, default);
        check(lookups == 2 && fallbacks == 2 && dns.SharedCount == 0,
            "video DNS does not coalesce across a DNS change");
        old.SetResult([First]);
        await a.WaitAsync(Limit);
        var c = dns.ResolveAsync(Host, default);
        check(dns.SharedCount == 1 && !c.IsCompleted, "old video DNS cleanup preserves the new operation");
        fresh.SetResult([Second]);
        await Task.WhenAll(b, c).WaitAsync(Limit);
        var cached = await dns.ResolveAsync(Host, default);
        check(cached.Single().Equals(Second) && lookups == 2 && fallbacks == 2 && dns.SharedCount == 1,
            "successful fallback keeps the existing ProbeDns cache policy");

        ProbeDns.ClearCache();
        var late = Pending();
        var stale = ProbeDns.ResolveWithStatusAsync(Host, default,
            (_, _) => Task.FromResult(Array.Empty<IPAddress>()), (_, _) => late.Task);
        ProbeDns.ClearCache();
        await dns.ResolveAsync(Host, default);
        late.SetResult([First]);
        await stale.WaitAsync(Limit);
        var status = await ProbeDns.ResolveWithStatusAsync(Host, default, NoFallback, NoFallback);
        check(status.UsedFallback && status.Addresses.Single().Equals(Second),
            "late fallback from a previous generation cannot overwrite the current DNS cache");
    }
}
