namespace ZapretUI.Services;

public sealed record VpnSiteGroup(string Name, bool Enabled, string[] Domains);

internal enum VpnGroupError { None, Name, Duplicate, Empty, Domain, DomainsLimit, GroupsLimit }

internal static class VpnGroups
{
    internal const int Limit = 32;
    internal const int NameLimit = 40;

    // null means an older installation. An empty array means the last group was deleted.
    internal static VpnSiteGroup[] Read(AppSettings settings)
    {
        var source = settings.VpnSiteGroups ??
            [new VpnSiteGroup(settings.Language == "en" ? "My sites" : "Мои сайты", true, settings.VpnCustomDomains ?? [])];
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<VpnSiteGroup>();
        foreach (var group in source.Take(Limit))
        {
            if (group == null || group.Domains == null) continue;
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in group.Domains.Take(VpnSites.Limit))
            {
                if (raw == null || VpnSites.Host(raw) is not { } host) continue;
                if (unique.Count >= VpnSites.Limit && !unique.Contains(host)) continue;
                unique.Add(host);
                hosts.Add(host);
            }
            if (hosts.Count == 0) continue;
            var name = group.Name?.Trim();
            if (!ValidName(name) || result.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
                name = NewName(result.Select(g => g.Name), settings.Language == "en");
            result.Add(new(name!, group.Enabled, hosts.Order(StringComparer.Ordinal).ToArray()));
        }
        return result.ToArray();
    }

    internal static string NewName(IEnumerable<string> existing, bool english)
    {
        var names = existing.Select(n => n.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0) return english ? "My sites" : "Мои сайты";
        for (int i = names.Count + 1; ; ++i)
        {
            string name = english ? $"Group {i}" : $"Группа {i}";
            if (!names.Contains(name)) return name;
        }
    }

    private static bool ValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= NameLimit &&
        !name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069');

    // A domain shared between groups stays on the VPN until the last referencing group is off.
    internal static string[] Active(IEnumerable<VpnSiteGroup> groups) =>
        groups.Where(g => g.Enabled).SelectMany(g => g.Domains)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();

    internal static VpnGroupError Validate(IReadOnlyList<VpnSiteGroup> groups, out int index)
    {
        index = 0;
        if (groups.Count > Limit) return VpnGroupError.GroupsLimit;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (; index < groups.Count; index++)
        {
            var group = groups[index];
            if (!ValidName(group.Name)) return VpnGroupError.Name;
            if (!names.Add(group.Name.Trim())) return VpnGroupError.Duplicate;
            if (group.Domains.Length == 0) return VpnGroupError.Empty;
            all.UnionWith(group.Domains);
            if (all.Count > VpnSites.Limit) return VpnGroupError.DomainsLimit;
        }
        index = -1;
        return VpnGroupError.None;
    }

    internal static void Migrate(AppSettings settings)
    {
        if (settings.VpnSiteGroups == null && settings.VpnCustomDomains == null) return;
        settings.VpnSiteGroups = Read(settings);
        settings.VpnCustomDomains = Active(settings.VpnSiteGroups);
    }

    // The old field is an active-only projection so that rolling back to 1.1.3 never enables disabled groups.
    internal static bool Save(AppSettings settings, VpnSiteGroup[] next, Func<bool> save)
    {
        if (Validate(next, out _) != VpnGroupError.None ||
            next.Any(g => g.Domains.Length > VpnSites.Limit || g.Domains.Any(d => VpnSites.Host(d) != d)))
            return false;
        var previous = settings.VpnSiteGroups;
        var legacy = settings.VpnCustomDomains;
        settings.VpnSiteGroups = next;
        settings.VpnCustomDomains = Active(next);
        if (save()) return true;
        settings.VpnSiteGroups = previous;
        settings.VpnCustomDomains = legacy;
        return false;
    }
}
