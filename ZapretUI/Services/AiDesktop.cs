using System.IO;
using System.Net;
using System.Text;

namespace ZapretUI.Services;

// The OS resolves a fixed name to a dedicated loopback socket. Xray forwards raw
// TCP to that same name through the VPN. TLS, HTTP/2 and WSS stay end-to-end.
internal static class AiDesktop
{
    internal sealed record Target(string Name, string Address)
    {
        public string Tag => "app-" + Name;
    }

    private static readonly Target[] OpenAI = new[]
    {
        "chatgpt.com", "ws.chatgpt.com", "api.openai.com", "auth.openai.com",
        "desktop.chat.openai.com", "chat.openai.com", "auth0.openai.com",
        "setup.auth.openai.com", "files.oaiusercontent.com", "cdn.oaistatic.com",
        "ab.chatgpt.com", "auth.chatgpt.com", "cdn.platform.openai.com",
        "platform.openai.com", "codex.openai.com"
    }.Select((name,i) => new Target(name, $"127.74.26.{i+1}")).ToArray();

    internal static bool HasOpenAI(string[] domains) => domains.Contains("chatgpt.com");
    internal static bool Selected(string[] domains) => HasOpenAI(domains);

    internal static IEnumerable<Target> For(string[] domains)
    {
        if (HasOpenAI(domains)) foreach (var target in OpenAI) yield return target;
    }

    internal static IEnumerable<object> Listeners(string[] domains)
    {
        foreach (var target in For(domains))
            yield return new {
                tag = target.Tag, listen = target.Address, port = 443, protocol = "dokodemo-door",
                settings = new { address = target.Name, port = 443, network = "tcp" }
            };
    }

    private static readonly string Hosts = Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");
    private sealed record Group(string Id, Target[] Targets)
    {
        internal string Begin => $"# ZapretUI {Id} desktop v1 BEGIN";
        internal string End => $"# ZapretUI {Id} desktop v1 END";
        internal string Block => "\r\n"+Begin+"\r\n"+
            string.Join("\r\n", Targets.Select(t => t.Address+" "+t.Name))+"\r\n"+End+"\r\n";
    }
    private static readonly Group OpenAIGroup = new("OpenAI", OpenAI);
    // Cleanup only. Match the exact block written by previous installs on upgrade or uninstall.
    private static readonly Group LegacyAntigravityGroup = new("Antigravity", [
        new("aicode.googleapis.com", "127.74.27.1"),
        new("daily-cloudcode-pa.googleapis.com", "127.74.27.2"),
        new("cloudcode-pa.googleapis.com", "127.74.27.3")
    ]);

    internal static bool Clear(string? file = null) => Apply([],file);

    internal static bool Apply(string[] domains, string? file = null)
    {
        string path = file ?? Hosts;
        var targets = For(domains).ToArray();
        if (!File.Exists(path) && targets.Length == 0) return false;
        byte[] before = File.ReadAllBytes(path);
        string current = Encoding.Latin1.GetString(before);
        string clean = current;
        foreach (var group in new[] { OpenAIGroup, LegacyAntigravityGroup })
        {
            clean = clean.Replace(group.Block, "", StringComparison.Ordinal);
            if (clean.Contains(group.Begin) || clean.Contains(group.End))
                throw new AiServices.ConfigError(UiText.Get("Блок ZapretUI в hosts изменён вручную. Проверьте файл."));
        }
        if (targets.Length == 0 && current == clean) return false;
        if (current.Contains('\0'))
            throw new AiServices.ConfigError(UiText.Get("Блок ZapretUI в hosts изменён вручную. Проверьте файл."));
        if (targets.Length != 0)
        {
            foreach (string line in clean.Split('\n'))
            {
                var fields = line.TrimStart('\u00ef','\u00bb','\u00bf').Split('#')[0]
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 2) continue;
                if (targets.Any(t => fields[0] == t.Address || fields.Skip(1).Any(f =>
                    f.TrimEnd('.').Equals(t.Name,StringComparison.OrdinalIgnoreCase))))
                    throw new AiServices.ConfigError(UiText.Get("В hosts уже есть запись для выбранного сервиса или адреса моста. Она сохранена."));
            }
        }
        var updated = clean + (HasOpenAI(domains) ? OpenAIGroup.Block : "");
        if (updated == current) return false;
        if ((File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
            throw new IOException();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp,Encoding.Latin1.GetBytes(updated));
            if (!File.ReadAllBytes(path).SequenceEqual(before)) throw new IOException();
            File.Replace(temp,path,null);
            return true;
        }
        finally { File.Delete(temp); }
    }

    internal static async Task VerifyAsync(string[] domains, CancellationToken ct)
    {
        for (int i=0; i<6; i++)
        {
            if (i>0) await Task.Delay(300,ct);
            bool ready = true;
            foreach (var target in For(domains).Take(4))
            {
                var ips = await Dns.GetHostAddressesAsync(target.Name,ct);
                if (ips.Length == 0 || ips.Any(ip => !ip.Equals(IPAddress.Parse(target.Address))))
                {
                    ready = false;
                    break;
                }
            }
            if (ready) return;
        }
        throw new AiServices.ConfigError(UiText.Get("Windows не применила маршрут приложения. Проверьте другой VPN или DNS-клиент."));
    }
}
