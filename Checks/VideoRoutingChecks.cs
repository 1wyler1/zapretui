using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ZapretUI.Services;

internal static class VideoRoutingChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const string cdn = "rr2---sn-abc.googlevideo.com";
        const string other = "r1---sn-def.googlevideo.com";
        var exact = VideoRelay.MediaExclusions($"^{cdn.ToUpperInvariant()}.  # comment\r\n{cdn}\n!{other}\n^googlevideo.com");
        check(exact.SequenceEqual([cdn]), "exact media exclusion survives case, comment and duplicate rules");
        check(VideoRelay.MediaExclusions("^googlevideo.com\nnot-googlevideo.com\n").Length == 0,
            "exact parent and unrelated domains do not exclude video servers");
        check(VideoRelay.MediaExclusions($"^{cdn}\n googlevideo.com  # all").SequenceEqual(["googlevideo.com"]),
            "parent excludes the entire media domain");
        var script = AiRouting.Script(["example.org"], 10001, 10002, exact);
        int vpn = script.IndexOf("127.0.0.1:10001", StringComparison.Ordinal);
        int excluded = script.IndexOf($"\"{cdn}\"", StringComparison.Ordinal);
        int relay = script.IndexOf("127.0.0.1:10002", StringComparison.Ordinal);
        check(vpn >= 0 && vpn < excluded && excluded < relay && !script.Contains(other),
              "combined PAC checks VPN sites, then exclusions, then the relay");

        CheckPageRoutes(check, cdn);
        CheckLoopbackRejections(check).GetAwaiter().GetResult();

        // Simulate PAC ownership changes without touching the user's Windows proxy.
        const string old = "old-combined.pac", next = "new-vpn.pac", foreign = "other.pac";
        (int Flags, string Url) state = (5, old);
        int writes = 0;
        void Set(int flags, string url) { writes++; state = (flags, url); }
        void Switch(Action<int, string> setter) => AiRouting.SwitchScript((5, old), next, () => state, setter);
        Switch(Set);
        check(state == (5, next) && writes == 1, "PAC replacement verified");

        state = (5, old);
        try { Switch((_, _) => { }); check(false, "ignored PAC update"); }
        catch (IOException) { check(state == (5, old), "ignored PAC update leaves the original script"); }
        try
        {
            Switch((flags, url) =>
            {
                Set(flags, url);
                if (url == next) throw new IOException();
            });
            check(false, "failure after WinINet applied the new PAC");
        }
        catch (IOException) { check(state == (5, old), "failed switch restores the combined PAC"); }

        state = (5, foreign);
        int before = writes;
        try { Switch(Set); check(false, "changed before switch"); }
        catch (AiServices.ConfigError) { check(state == (5, foreign) && writes == before, "foreign PAC preserved before switch"); }
        state = (5, old);
        try { Switch((_, _) => Set(5, foreign)); check(false, "changed during switch"); }
        catch (IOException) { check(state == (5, foreign) && writes == before + 1, "rollback never overwrites a foreign PAC"); }

        state = (5, old);
        try { Switch((flags, url) => Set(url == next ? 15 : flags, url)); check(false, "mixed proxy flags"); }
        catch (IOException) { check(state == (11, ""), "rollback preserves manual proxy and auto-detect"); }
        state = (5, old);
        int reads = 0;
        before = writes;
        try
        {
            AiRouting.RestoreScript((1, ""), old, () => ++reads == 1 ? state : (5, foreign), Set);
            check(false, "change during removal");
        }
        catch (AiServices.ConfigError) { check(writes == before, "foreign PAC untouched during removal"); }
    }

    private static void CheckPageRoutes(Action<bool, string> check, string cdn)
    {
        const string root = "youtube.com", www = "www.youtube.com";
        foreach (var host in new[] { root, www })
        {
            string line = $"CONNECT {host.ToUpperInvariant()}:443 HTTP/1.1";
            check(VideoRelay.Destination(line, true) == host && VideoRelay.Destination(line) == null,
                "YouTube pages use the page port only " + host);
        }
        string media = $"CONNECT {cdn}:443 HTTP/1.1";
        check(VideoRelay.Destination(media) == cdn && VideoRelay.Destination(media, true) == null,
            "media hosts use the media port only");
        foreach (var authority in new[] { "www.youtube.com:80", "youtube.com", "youtube.com.invalid:443",
            "notyoutube.com:443", "music.youtube.com:443", "youtubei.googleapis.com:443",
            "user@www.youtube.com:443", "127.0.0.1:443", "[::1]:443" })
            check(VideoRelay.Destination($"CONNECT {authority} HTTP/1.1", true) == null,
                "page proxy rejects " + authority);
        check(VideoRelay.Destination("GET www.youtube.com:443 HTTP/1.1", true) == null,
            "page proxy accepts CONNECT only");

        var excludedPages = VideoRelay.MediaExclusions("YouTube.com. # site\n^www.youtube.com\n");
        check(excludedPages.Order(StringComparer.Ordinal).SequenceEqual([www, root]),
            "site exclusion includes both page hosts once");
        var apexOnly = VideoRelay.MediaExclusions("^youtube.com\n!www.youtube.com");
        check(apexOnly.SequenceEqual([root]), "exact apex exclusion keeps www available");
        var mixed = VideoRelay.MediaExclusions($"^WWW.YouTube.Com.\n{cdn}\nyoutube.com.invalid");
        check(mixed.Order(StringComparer.Ordinal).SequenceEqual([cdn, www]),
            "exact www exclusion coexists with a media exclusion");
        check(VideoRelay.MediaExclusions("youtube.com\ngooglevideo.com").SequenceEqual(["googlevideo.com"]),
            "media parent still disables the entire relay");

        const string pageProxy = "PROXY 127.0.0.1:10003; DIRECT";
        var combined = AiRouting.Script(["example.org"], 10001, 10002, [], 10003);
        int vpn = combined.IndexOf("127.0.0.1:10001", StringComparison.Ordinal);
        int page = combined.IndexOf(pageProxy, StringComparison.Ordinal);
        check(vpn >= 0 && vpn < page && combined.Contains(www),
            "explicit VPN routes take priority over the YouTube DNS fallback");
        check(!combined.Contains("dnsResolve("), "PAC must not depend on a second lookup in the browser");
        check(!AiRouting.Script([], 0, 10002).Contains(www),
            "media-only PAC leaves page DNS alone");
        // The media rule may serialize the full exclusions array. Inspect just the page rule.
        check(!YouTubePage.PacRule(10003, excludedPages).Contains(pageProxy),
            "fully excluded pages cannot use the page proxy");
        var onlyApex = YouTubePage.PacRule(10003, mixed);
        check(!onlyApex.Contains(www) && onlyApex.Contains(root) && onlyApex.Contains(pageProxy),
            "www exclusion keeps the apex fallback");
        var onlyWww = YouTubePage.PacRule(10003, apexOnly);
        check(onlyWww.Contains(www) && !onlyWww.Contains("\"youtube.com\"") && !onlyWww.Contains("'youtube.com'"),
            "exact apex exclusion keeps only the www fallback");
    }

    // Both authorities are rejected locally before DNS or any upstream connection.
    private static async Task CheckLoopbackRejections(Action<bool, string> check)
    {
        using var relay = new VideoRelay(_ => { });
        check(relay.PagePort > 0 && relay.Port > 0 && relay.PagePort != relay.Port,
            "page and media listeners have different ports");
        check(relay.PageRoute(false) == relay.PagePort && relay.PageRoute(true) == 0,
            "per-app routing preserves the browser as owner of new page connections");
        var apps = AiRouting.Script([], 0, relay.Port, [], relay.PageRoute(true));
        check(!apps.Contains("www.youtube.com") && apps.Contains("127.0.0.1:" + relay.Port + ";"),
            "per-app VPN skips the page rule and retains media handling");
        var before = relay.Snapshot();
        foreach (var (port, host) in new[] { (relay.PagePort, "youtube.com.invalid"), (relay.Port, "127.0.0.1"),
            (relay.PagePort, "www.youtube.com") })
        {
            relay.PagesPaused = host == "www.youtube.com";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
            var stream = client.GetStream();
            var request = Encoding.ASCII.GetBytes($"CONNECT {host}:443 HTTP/1.1\r\nHost: {host}:443\r\n\r\n");
            await stream.WriteAsync(request, timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.ASCII);
            var status = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            check(status?.StartsWith("HTTP/1.1 502 ", StringComparison.Ordinal) == true,
                "invalid CONNECT gets an explicit 502 on loopback " + host);
        }
        var after = relay.Snapshot();
        check(after == before,
            "rejected CONNECT requests do not count as page or media failures");
    }
}
