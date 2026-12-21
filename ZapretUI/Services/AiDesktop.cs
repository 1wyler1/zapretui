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

    // Consumer API endpoints only. Never redirect accounts.google.com or the global OAuth token endpoint.
    internal static readonly Target[] Antigravity = new[]
    {
        "aicode.googleapis.com", "daily-cloudcode-pa.googleapis.com", "cloudcode-pa.googleapis.com"
    }.Select((name,i) => new Target(name, $"127.74.27.{i+1}")).ToArray();

    // Read persistent scopes. Our own process may still have a stale inherited value.
    internal static bool HasAntigravityProxy(string[] domains, string? user, string? machine) =>
        HasAntigravity(domains) && (!string.IsNullOrWhiteSpace(user) || !string.IsNullOrWhiteSpace(machine));

    internal static bool HasAntigravityProxy(string[] domains) =>
        HasAntigravityProxy(domains, Environment.GetEnvironmentVariable("AG_LS_PROXY", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("AG_LS_PROXY", EnvironmentVariableTarget.Machine));

    internal static bool HasOpenAI(string[] domains) => domains.Contains("chatgpt.com");
    internal static bool HasAntigravity(string[] domains) =>
        domains.Contains("gemini.google.com") && Antigravity.All(t => domains.Contains(t.Name));
    internal static bool Selected(string[] domains) => HasOpenAI(domains) || HasAntigravity(domains);

    internal static IEnumerable<Target> For(string[] domains)
    {
        if (HasOpenAI(domains)) foreach (var target in OpenAI) yield return target;
        if (HasAntigravity(domains)) foreach (var target in Antigravity) yield return target;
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
    private static readonly Group AntigravityGroup = new("Antigravity", Antigravity);

    internal static bool Clear(string? file = null) => Apply([],file);

    internal static bool Apply(string[] domains, string? file = null)
    {
        string path = file ?? Hosts;
        var targets = For(domains).ToArray();
        if (!File.Exists(path) && targets.Length == 0) return false;
        byte[] before = File.ReadAllBytes(path);
        string current = Encoding.Latin1.GetString(before);
        string clean = current;
        foreach (var group in new[] { OpenAIGroup, AntigravityGroup })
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
        var updated = clean + (HasOpenAI(domains) ? OpenAIGroup.Block : "") +
            (HasAntigravity(domains) ? AntigravityGroup.Block : "");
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
            foreach (var target in For(domains).Where(t => OpenAI.Take(4).Contains(t) || Antigravity.Contains(t)))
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
