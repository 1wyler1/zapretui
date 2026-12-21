using System.IO;

namespace ZapretUI.Services;

internal static class ReleaseHistory
{
    internal static Version? Previous(string marker, Version current)
    {
        var parts = marker.Split('|');
        if (parts.Length != 2 || parts[0] != GitHubUpdates.Label(current) ||
            !Version.TryParse(parts[1], out var old) || old.Build < 0) return null;
        var version = new Version(old.Major, old.Minor, old.Build);
        return GitHubUpdates.Compare(version,current)<0 ? version : null;
    }

    internal static string Installed(Version current, bool english)
    {
        Version? previous = null;
        try
        {
            var file = new FileInfo(Path.Combine(AppContext.BaseDirectory, "upgrade-from.txt"));
            if (file.Exists && file.Length <= 96)
                previous = Previous(File.ReadAllText(file.FullName), current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var app = typeof(ReleaseHistory).Assembly;
        var history = new Dictionary<string, string>();
        const string prefix = "ZapretUI.Changes-";
        foreach (var name in app.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".txt", StringComparison.Ordinal)) continue;
            using var reader = new StreamReader(app.GetManifestResourceStream(name)!);
            history[name[prefix.Length..^4]] = reader.ReadToEnd();
        }
        return Format(history, previous, current, english);
    }

    internal static string Available(AppRelease release, Version current, bool english)
    {
        if (release.History != null)
        {
            var history = new Dictionary<string,string>();
            foreach (var (number, notes) in release.History)
                if (Version.TryParse(number, out var wire))
                    history[GitHubUpdates.PublicVersion(wire).ToString()] = notes;
            var text = Format(history, current, GitHubUpdates.PublicVersion(Version.Parse(release.Version)), english);
            if (text.Length > 0) return text;
        }
        return Localize(release.Notes, english);
    }

    private static string Localize(string notes, bool english)
    {
        var lines = notes.ReplaceLineEndings("\n").Split('\n');
        // The old manifest also carries a mixed-language footer for legacy clients.
        int end = Array.FindIndex(lines, line => line.Trim() == "Ранее · Earlier versions");
        if (end < 0) end = lines.Length;
        int separator = Array.FindIndex(lines, 0, end, line =>
            line.Trim().TrimStart('#').Trim().Equals("English", StringComparison.OrdinalIgnoreCase));
        int start = 0;
        if (separator >= 0)
        {
            if (english) start = separator + 1;
            else end = separator;
        }
        return string.Join("\n", lines, start, end - start).Trim().Replace("\n\n•", "\n•");
    }

    internal static string Format(Dictionary<string,string> history, Version? previous, Version latest, bool english)
    {
        if (!history.TryGetValue(latest.ToString(), out var current) || string.IsNullOrWhiteSpace(current)) return "";
        var sections = new List<string> { Localize(current, english) };
        if (previous != null)
        {
            var older = new SortedDictionary<Version,string>(Comparer<Version>.Create(GitHubUpdates.Compare));
            foreach (var (key, notes) in history)
                if (Version.TryParse(key, out var v) && v.Build >= 0 && v.Revision < 0 &&
                    GitHubUpdates.Compare(v,previous)>0 && GitHubUpdates.Compare(v,latest)<0 && !string.IsNullOrWhiteSpace(notes))
                    older[v] = notes;
            foreach (var (version, notes) in older.Reverse())
                sections.Add($"ZapretUI {GitHubUpdates.Label(version)}\n\n{Localize(notes, english)}");
        }
        return string.Join("\n\n", sections);
    }
}
