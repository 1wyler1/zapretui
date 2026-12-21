using System.Net;

namespace ZapretUI.Services;

internal static class VpnSites
{
    internal const int Limit = 100;


    // Only persist host names. Discard paths, fragments, query strings and duplicates.
    internal static string? Host(string input)
    {
        var s = input.Trim();
        if (s.Length == 0 || s.Any(char.IsWhiteSpace) || s.Contains('\\')) return null;
        if (!s.Contains("://",StringComparison.Ordinal)) s = "https://" + s;
        if (!Uri.TryCreate(s,UriKind.Absolute,out var url) || url.Scheme is not ("https" or "http") ||
            url.UserInfo.Length != 0 || !url.IsDefaultPort || url.HostNameType != UriHostNameType.Dns) return null;
        string host;
        try { host = url.IdnHost.ToLowerInvariant().TrimEnd('.'); }
        catch (UriFormatException) { return null; }
        if (host.Length > 253 || IPAddress.TryParse(host,out _)) return null;
        var labels = host.Split('.');
        if (labels.Length < 2 || labels[^1] is "local" or "localhost" or "lan" or "internal" or "home" ||
            labels[^1].All(char.IsAsciiDigit) || labels.Any(x=>x.Length is 0 or >63 ||
            x[0]=='-' || x[^1]=='-' || x.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='-'))) return null;
        return host;
    }

    internal static bool TryParse(string text,out string[] domains,out int invalidLine)
    {
        domains = [];
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        invalidLine=0;
        foreach (var line in text.Split('\n'))
        {
            invalidLine++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (Host(line) is not { } host) return false;
            set.Add(host);
            if (set.Count > Limit) { invalidLine=-1; return false; }
        }
        invalidLine=0;
        domains=set.Order(StringComparer.Ordinal).ToArray();
        return true;
    }

    internal static string[] Selected(AppSettings settings)
    {
        var hosts=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var s in (settings.VpnCustomDomains ?? []).Take(Limit))
            if(s!=null && Host(s) is { } h) hosts.Add(h);
        return hosts.ToArray();
    }
}