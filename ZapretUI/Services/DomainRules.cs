using System.IO;

namespace ZapretUI.Services;

internal static class DomainRules
{
    internal static string? Normalize(string? input,bool keepWww=false)
    {
        if(string.IsNullOrWhiteSpace(input)) return null;
        var s=input.Trim();
        bool exact=s.StartsWith('^');
        if(exact) s=s[1..];
        if(s.Any(char.IsWhiteSpace) || s.Contains('\\')) return null;
        if(!s.Contains("://",StringComparison.Ordinal)) s="https://"+s;
        if(!Uri.TryCreate(s,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length!=0 || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            return null;
        try { s=uri.IdnHost.TrimEnd('.').ToLowerInvariant(); }
        catch(UriFormatException) { return null; }
        if(!keepWww && !exact && s.StartsWith("www.",StringComparison.Ordinal)) s=s[4..];
        if(!s.Contains('.') || !ProbeDns.ValidHost(s) ||
            s.Split('.').Any(label=>label.Length>63 || label.StartsWith('-') || label.EndsWith('-'))) return null;
        return exact ? "^"+s : s;
    }

    internal static HashSet<string> Read(string? path) => File.Exists(path)
            ? File.ReadLines(path).Select(x => x.Split('#',2)[0].Trim().TrimEnd('.'))
                .Where(x => x.Length > 0 && x[0] is not ('!' or ';' or '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
    internal static bool Matches(string name, HashSet<string> rules)
    {
        if (rules.Contains("^" + name)) return true;
        while (true)
        {
            if (rules.Contains(name)) return true;
            int dot = name.IndexOf('.');
            if (dot < 0) return false;
            name = name[(dot + 1)..];
        }
    }

    internal sealed record Result(bool Included,bool Excluded,bool Vpn)
    {
        internal string Label(bool en) => (Included,Excluded) switch
        {
            (true,true) => en ? "Exclusion takes priority" : "Конфликт · исключение важнее",
            (_,true) => en ? "Excluded" : "В исключениях",
            (true,_) => en ? "In domain list" : "В списке обхода",
            _ => en ? "No general domain rule" : "Нет в общем списке доменов"
        };
    }

    internal static Result Match(string host,string include,string exclude,string lists,string[] vpn) =>
        new(Matches(host,Read(include)) || Matches(host,Read(Path.Combine(lists,"list-general.txt"))),
            Matches(host,Read(exclude)) || Matches(host,Read(Path.Combine(lists,"list-exclude.txt"))),
            Matches(host,new HashSet<string>(vpn,StringComparer.OrdinalIgnoreCase)));
}
