using System.IO;
using System.Text;
using System.Text.RegularExpressions;
namespace ZapretUI.Services;

internal static class LegacyHosts
{
    public static bool CleanLegacyHosts() =>
        CleanLegacyHosts(Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts"));

    internal static bool CleanLegacyHosts(string path)
    {
        if (!File.Exists(path)) return false;
        byte[] bytes = File.ReadAllBytes(path);
        string source = Encoding.Latin1.GetString(bytes);
        if (!source.Contains("# ZapretUI Gemini / ")) return false;
        string clean = Regex.Replace(source,
            @"\r?\n[0-9.]+ gemini\.google\.com # ZapretUI Gemini / (?:AI Services|Pereval)(?:\r?\n|\z)",
            match => match.Index + match.Length == source.Length ? "" : Environment.NewLine);
        if (source == clean) return false;
        if (source.Contains('\0') || (File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
            throw new IOException();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, Encoding.Latin1.GetBytes(clean));
            if (!File.ReadAllBytes(path).SequenceEqual(bytes)) throw new IOException();
            File.Replace(temp, path, null);
            return true;
        }
        finally { File.Delete(temp); }
    }
}
