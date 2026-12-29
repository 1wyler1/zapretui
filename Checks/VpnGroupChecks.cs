using System.Text.Json;
using ZapretUI.Services;

internal static class VpnGroupChecks
{
    internal static void Run(Action<bool, string> check)
    {
        static AppSettings Reload(AppSettings saved)
        {
            var result = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(saved))!;
            VpnGroups.Migrate(result);
            return result;
        }

        check(VpnGroups.Read(new AppSettings()).Length == 0, "New profile has no implicit VPN domain groups");
        var prior = new AppSettings
        {
            VpnCustomDomains = ["twitch.tv", "https://Example.org/path?q=hidden", "example.org", "localhost"],
            AiSelectedSites = []
        };
        var migrated = Reload(prior);
        check(migrated.VpnSiteGroups is [{ Name: "Мои сайты", Enabled: true, Domains: ["example.org", "twitch.tv"] }],
            "Migrate 1.1.3 sites to a single enabled group");
        check(migrated.AiSelectedSites is [] && VpnSites.Selected(migrated).SequenceEqual(VpnSites.Selected(prior)) &&
              !JsonSerializer.Serialize(migrated).Contains("hidden"), "Migration preserves route selection and drops URL details");
        check(Reload(new AppSettings { Language = "en", VpnCustomDomains = ["example.org"] }).VpnSiteGroups is [{ Name: "My sites" }],
            "English legacy group name");
        check(JsonSerializer.Serialize(Reload(migrated)) == JsonSerializer.Serialize(migrated), "Migration is idempotent");
        VpnSiteGroup video = new("Twitch", true, ["example.org", "twitch.tv"]);
        VpnSiteGroup work = new("Работа", false, ["example.org", "work.org"]);
        var settings = new AppSettings();
        check(VpnGroups.Save(settings, [video, work], () => true), "Save group edits");
        var stored = Reload(settings);
        check(stored.VpnSiteGroups is [{ Enabled:true }, { Enabled:false, Name:"Работа", Domains:["example.org","work.org"] }],
            "Save enabled, disabled and named groups");
        check(VpnSites.Selected(stored).SequenceEqual(video.Domains) &&
              stored.VpnCustomDomains!.SequenceEqual(video.Domains), "Legacy clients see only active sites");
        check(VpnSites.TwitchPlayback.All(host => VpnSites.Routes([], VpnSites.Selected(stored)).Contains(host)),
            "Enabled Twitch group expands player dependencies");
        check(VpnGroups.Active([video, work with { Enabled=true }]).SequenceEqual(["example.org","twitch.tv","work.org"]),
            "Two enabled groups share one route per host");
        check(VpnGroups.Save(stored, [video with { Enabled=false }, work with { Enabled=true }], () => true) &&
              VpnSites.Routes([], VpnSites.Selected(stored)).SequenceEqual(["example.org","work.org"]),
            "Turning off Twitch removes player dependencies without dropping shared hosts");
        var before = JsonSerializer.Serialize(stored);
        check(!VpnGroups.Save(stored, [video], () => false) && JsonSerializer.Serialize(stored) == before,
            "Failed settings write reverts both groups and old client projection");
        check(VpnGroups.Save(stored, [work], () => true) && VpnSites.Selected(Reload(stored)).Length == 0 &&
              stored.VpnCustomDomains is [] && stored.VpnSiteGroups!.Length == 1, "All groups off keeps lists without enabling sites");
        check(VpnGroups.Save(stored, [], () => true) && Reload(stored).VpnSiteGroups is [] &&
              VpnSites.Selected(stored).Length == 0, "Remove last group");
        check(VpnSites.Selected(new AppSettings { VpnSiteGroups = [], VpnCustomDomains = ["stale.org"] }).Length == 0,
            "Empty group array wins over stale legacy data");
        check(VpnGroups.Validate([video, work with { Name=" twitch " }], out var error) == VpnGroupError.Duplicate && error == 1,
            "Trim and reserve names ignoring case");
        check(VpnGroups.NewName(["Group 2", "group 3"], true) == "Group 4", "Generate a new name after removals");
        foreach (var bad in new[] { " ", "bad\nname", "a\u202eb", new string('A', VpnGroups.NameLimit+1) })
            check(VpnGroups.Validate([video with { Name=bad }], out _) == VpnGroupError.Name, "Reject invalid group name");
        check(VpnGroups.Validate([work with { Domains=[] }], out _) == VpnGroupError.Empty, "No silently ignored empty group");
        var max = Enumerable.Range(0,VpnSites.Limit).Select(i=>$"test{i}.org").ToArray();
        check(VpnGroups.Validate([video with { Domains=max }, work], out var index) == VpnGroupError.DomainsLimit && index == 1,
            "All groups share a unique-domain budget, even disabled ones");
        check(VpnGroups.Validate([video with { Domains=max }, work with { Domains=max }], out _) == VpnGroupError.None,
            "Shared sites count once");
        check(VpnGroups.Validate(Enumerable.Repeat(video,VpnGroups.Limit+1).ToArray(), out _) == VpnGroupError.GroupsLimit,
            "Group count bounded");
        check(!VpnGroups.Save(stored,[video with { Domains=["https://example.org/private"] }], () => throw new Exception()),
            "Raw URLs cannot reach settings persistence");
        var broken = new AppSettings
        {
            VpnSiteGroups = [null!,new(null!,true,null!),new(" ",false,["localhost","127.0.0.1","work.org"]),
                             new("Работа", true, ["https://example.org/index", null!]), new("работа", false, ["work.org"])],
            VpnCustomDomains = ["wrong.org"]
        };
        var recovered = Reload(broken);
        check(VpnSites.Selected(recovered).SequenceEqual(["example.org"]) &&
              recovered.VpnSiteGroups!.Select(g=>g.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()==3,
            "Malformed entries cannot activate legacy or disabled routes");
    }
}
