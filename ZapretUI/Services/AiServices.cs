using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace ZapretUI.Services;

internal static class AiServices
{
    // Name is also the persisted selection key for older versions.
    internal sealed record Site(string Name, string[] Domains);
    internal static string[] DomainsFor(Site[] sites) =>
        sites.SelectMany(s => s.Domains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static readonly Site[] Sites =
    [
        new("Gemini", ["gemini.google.com", "gemini.gstatic.com", "geminiweb-pa.clients.google.com",
            "geminiweb-pa.clients6.google.com", "geminiweb-pa.googleapis.com", "bard.google.com",
            "generativelanguage.googleapis.com", "proactivebackend-pa.googleapis.com", "robinfrontend-pa.googleapis.com",
            "waa-pa.clients6.google.com", "signaler-pa.clients6.google.com"]),
        new("ChatGPT + Codex", ["chatgpt.com", "openai.com", "oaistatic.com", "oaiusercontent.com"]),
        new("Claude", ["claude.ai", "claudeusercontent.com"]),
        new("AI Studio", ["aistudio.google.com", "generativelanguage.googleapis.com",
            "alkalimakersuite-pa.googleapis.com", "proactivebackend-pa.googleapis.com"])
    ];

    internal sealed class ConfigError(string message, Exception? cause = null) : Exception(message,cause);
    internal sealed record Profile(string Protocol, object Outbound, bool Subscription = false);

    internal static Profile Parse(string input)
    {
        try { return ParseCore(input.Trim()); }
        catch (ConfigError) { throw; }
        catch (Exception) { throw new ConfigError(UiText.Get("Проверьте формат ключа, адрес и порт сервера.")); }
    }

    private static Profile ParseCore(string key)
    {
        if (key.Length is < 8 or > 32768 || key.Any(char.IsControl))
            throw new ConfigError(UiText.Get("Вставьте один полный ключ VLESS, Trojan или Shadowsocks."));
        string core = key.Split('#', 2)[0];
        if (core.Contains('\\') || core.Any(char.IsWhiteSpace)) throw new FormatException();
        if (core.StartsWith("ss://", StringComparison.OrdinalIgnoreCase))
            return ParseShadowsocks(core[5..]);
        var uri = new Uri(core, UriKind.Absolute);
        if (uri.Scheme is not ("vless" or "trojan") || uri.Port < 1 || uri.Host.Length == 0 ||
            uri.UserInfo.Length == 0) throw new FormatException();

        var args = HttpUtility.ParseQueryString(uri.Query);
        // Preserve literal '+' in Base64 parameters without breaking form-encoded JSON.
        if (uri.Query.Contains('+'))
        {
            var binaryArgs = HttpUtility.ParseQueryString(uri.Query.Replace("+", "%2B"));
            foreach (string name in new[] { "echConfigList", "ech", "pbk", "pqv", "pcs", "encryption" })
                if (binaryArgs[name] != null) args[name] = binaryArgs[name];
        }
        string Get(string k, string fallback = "") => args[k] is { Length: > 0 } v ? v : fallback;
        var address = uri.IdnHost;
        var port = uri.Port;
        string user = Uri.UnescapeDataString(uri.UserInfo);
        string network = Get("type", "tcp").ToLowerInvariant();
        network = network switch { "splithttp" => "xhttp", "websocket" => "ws", _ => network };
        string security = Get("security", uri.Scheme == "trojan" ? "tls" : "none").ToLowerInvariant();
        if (new[] { "allowInsecure", "insecure" }.Any(k => Get(k,"false").Trim().ToLowerInvariant() is not ("false" or "0")))
            throw new ConfigError(UiText.Get("Ключ отключает проверку сертификата. Нужен профиль с проверкой TLS."));
        if (security is not ("tls" or "reality" or "none") ||
            (security == "none" && (uri.Scheme == "trojan" || !Get("encryption").StartsWith("mlkem768x25519plus.", StringComparison.Ordinal))))
            throw new ConfigError(UiText.Get("Нужен защищённый профиль TLS, REALITY или VLESS Encryption."));
        string header = Get("headerType","none").Trim().ToLowerInvariant();
        if (header is not ("none" or "http") || (header == "http" && network is not ("tcp" or "raw")))
            throw new ConfigError(UiText.Get("Проверьте headerType. Для TCP и RAW поддерживаются none и http."));
        string extra = Get("extra").Trim();
        if (extra is "{}" or "null" or "none") extra = "";
        if (extra.Length > 0 && network != "xhttp")
            throw new ConfigError(UiText.Get("Поле extra поддерживается для XHTTP. Проверьте type в профиле."));
        string ech = Get("echConfigList",Get("ech"));
        if (ech is "none" or "null") ech = "";
        if (ech.Length > 0 && security != "tls")
            throw new ConfigError(UiText.Get("Параметр ECH применим только к TLS."));

        var stream = new Dictionary<string, object> { ["network"] = network, ["security"] = security };
        var sni = Get("sni", Get("host", address).Split(',')[0].Trim());
        if (security == "tls")
        {
            var tls = new Dictionary<string,object> { ["serverName"] = sni, ["fingerprint"] = Get("fp","chrome") };
            if (Get("alpn") != "") tls["alpn"] = Get("alpn").Split(',',StringSplitOptions.RemoveEmptyEntries);
            if (ech.Length > 0) tls["echConfigList"] = ech;
            if (Get("pcs") != "") tls["pinnedPeerCertSha256"] = Get("pcs");
            if (Get("vcn") != "") tls["verifyPeerCertByName"] = Get("vcn");
            stream["tlsSettings"] = tls;
        }
        if (security == "reality")
        {
            if (Get("pbk") == "" || Get("sni") == "")
                throw new ConfigError(UiText.Get("Для REALITY нужны параметры pbk и sni."));
            stream["realitySettings"] = new { serverName = sni, fingerprint = Get("fp","chrome"),
                password = Get("pbk"), shortId = Get("sid"), spiderX = Get("spx"), mldsa65Verify = Get("pqv") };
        }
        switch (network)
        {
            case "tcp": case "raw":
                if (header == "http")
                {
                    var split = StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries;
                    var path = Get("path","/").Split(',',split);
                    var hosts = Get("host",sni).Split(',',split);
                    if (path.Concat(hosts).Any(v => v.Any(char.IsControl))) throw new FormatException();
                    var request = new { path, headers = new { Host = hosts } };
                    stream["tcpSettings"] = new { header = new { type = "http", request } };
                }
                break;
            case "httpupgrade":
                stream["httpupgradeSettings"] = new { path = Get("path","/"), host = Get("host",sni) };
                break;
            case "ws": stream["wsSettings"] = new { path = Get("path","/"), host = Get("host",sni) }; break;
            case "grpc": stream["grpcSettings"] = new { serviceName = Get("serviceName"),
                authority = Get("authority"), multiMode = Get("mode") == "multi" }; break;
            case "xhttp":
                var xhttp = new Dictionary<string,object> {
                    ["path"] = Get("path","/"), ["host"] = Get("host", sni), ["mode"] = Get("mode","auto")
                };
                if (extra.Length > 0) xhttp["extra"] = ParseExtra(extra);
                stream["xhttpSettings"] = xhttp;
                break;
            default: throw new ConfigError(UiText.Get("Поддерживаются TCP, WebSocket, HTTPUpgrade, gRPC и XHTTP."));
        }
        object settings = uri.Scheme == "vless"
            ? new { vnext = new[] { new { address, port, users = new[] {
                new { id = user, encryption = Get("encryption","none"), flow = Get("flow") } } } } }
            : new { servers = new[] { new { address, port, password = user } } };
        return new(uri.Scheme.ToUpperInvariant(), new { tag = "vpn", protocol = uri.Scheme, settings, streamSettings = stream });
    }

    private static JsonElement ParseExtra(string data)
    {
        try
        {
            if (data.StartsWith("%7B",StringComparison.OrdinalIgnoreCase)) data = Uri.UnescapeDataString(data);
            if (!data.StartsWith('{')) data = Decode(data.Replace(' ', '+'));
            using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 12 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new FormatException();
            // A link must never introduce file paths, socket options or arbitrary Xray configuration.
            CheckUnique(root);
            foreach (var field in root.EnumerateObject())
            {
                if (field.Name is not ("path" or "host" or "mode" or "headers" or "xmux" or "noGRPCHeader" or
                    "noSSEHeader" or "xPaddingBytes" or "xPaddingObfsMode" or "xPaddingKey" or "xPaddingHeader" or
                    "xPaddingPlacement" or "xPaddingMethod" or "sessionPlacement" or "sessionKey" or "seqPlacement" or
                    "seqKey" or "uplinkDataPlacement" or "uplinkDataKey" or "uplinkHTTPMethod" or "scMaxEachPostBytes" or
                    "scMinPostsIntervalMs" or "scMaxBufferedPosts" or "scStreamUpServerSecs" or "downloadSettings"))
                    throw new FormatException();
                if (field.Name == "downloadSettings" &&
                    field.Value.ValueKind != JsonValueKind.Null)
                    ValidateDownload(field.Value);
            }
            return root.Clone();
        }
        catch (ConfigError) { throw; }
        catch (Exception) { throw new ConfigError(UiText.Get("Не удалось прочитать extra для XHTTP. Нужен JSON-объект.")); }
    }

    private static void CheckUnique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var child in value.EnumerateArray()) CheckUnique(child);
        if (value.ValueKind != JsonValueKind.Object) return;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in value.EnumerateObject())
        {
            if (!keys.Add(entry.Name)) throw new FormatException();
            CheckUnique(entry.Value);
        }
    }

    private static void ValidateDownload(JsonElement value)
    {
        if (!value.TryGetProperty("security",out var security) || security.GetString() is not ("tls" or "reality") ||
            (value.TryGetProperty("address",out var addr) && !NetworkPolicy.PublicHost(addr.GetString() ?? "")) ||
            (value.TryGetProperty("port",out var port) && (!port.TryGetInt32(out var n) || n is <1 or >65535)) ||
            (value.TryGetProperty("network",out var network) && network.GetString() is not ("xhttp" or "splithttp")))
            throw new FormatException();
        foreach (var field in value.EnumerateObject())
        {
            string[]? fields = field.Name switch
            {
                "address" or "port" or "network" or "security" => null,
                "tlsSettings" => ["serverName","fingerprint","alpn","echConfigList","pinnedPeerCertSha256","verifyPeerCertByName","allowInsecure"],
                "realitySettings" => ["serverName","fingerprint","publicKey","password","shortId","spiderX","mldsa65Verify","show"],
                "xhttpSettings" or "splithttpSettings" => ["path","host","mode","headers","xmux","noGRPCHeader","noSSEHeader","xPaddingBytes"],
                _ => throw new ConfigError(UiText.Get("В extra есть неподдерживаемые настройки канала загрузки."))
            };
            if (fields == null || field.Value.ValueKind == JsonValueKind.Null) continue;
            foreach (var item in field.Value.EnumerateObject())
                if (!fields.Contains(item.Name) || (item.Name == "allowInsecure" && item.Value.ValueKind != JsonValueKind.False))
                    throw new ConfigError(UiText.Get("Не поддерживается вложенная настройка XHTTP downloadSettings."));
        }
    }

    private static string Decode(string value)
    {
        string b = value.Replace('-', '+').Replace('_', '/');
        return new UTF8Encoding(false,true).GetString(Convert.FromBase64String(b.PadRight((b.Length+3)/4*4,'=')));
    }

    private static Profile ParseShadowsocks(string text)
    {
        var parts = text.Split('?',2);
        if (parts.Length > 1 && HttpUtility.ParseQueryString(parts[1])["plugin"] != null)
            throw new ConfigError(UiText.Get("Внешние плагины Shadowsocks не поддерживаются."));
        string data = parts[0];
        if (!data.Contains('@')) data = Decode(data);
        int at = data.LastIndexOf('@');
        if (at <= 0) throw new FormatException();
        string login = data[..at];
        if (!login.Contains(':')) login = Decode(Uri.UnescapeDataString(login));
        int colon = login.IndexOf(':');
        if (colon < 1 || colon == login.Length-1) throw new FormatException();
        string method = login[..colon], password = Uri.UnescapeDataString(login[(colon+1)..]);
        if (method is not ("aes-128-gcm" or "aes-256-gcm" or "chacha20-ietf-poly1305" or
            "2022-blake3-aes-128-gcm" or "2022-blake3-aes-256-gcm" or "2022-blake3-chacha20-poly1305"))
            throw new ConfigError(UiText.Get("Этот шифр Shadowsocks не поддерживается."));
        var server = new Uri("ss://" + data[(at+1)..]);
        if (server.Port < 1 || server.Host.Length == 0 || server.UserInfo.Length != 0) throw new FormatException();
        return new("Shadowsocks", new { tag = "vpn", protocol = "shadowsocks",
            settings = new { servers = new[] { new { address = server.IdnHost, port = server.Port, method, password } } } });
    }

    private static IEnumerable<object> RoutingRules(string[] domains,bool diagnostic)
    {
        if(domains.Length>0)
            yield return new { type = "field", domain = domains.Select(d => "domain:" + d).ToArray(),
                network = "tcp", port = "443", outboundTag = "vpn" };
        if(diagnostic)
            yield return new { type="field", inboundTag=new[]{"diagnostic"}, domain=new[]{"full:speed.cloudflare.com"},
                network="tcp", port="443", outboundTag="vpn" };
    }

    internal static string Config(Profile profile, string[] domains, int port, int? checkPort = null, string[]? desktopDomains = null) =>
        JsonSerializer.Serialize(new
        {
            log = new { loglevel = "warning" },
            inbounds = new[] { new { listen = "127.0.0.1", port, protocol = "http", tag = "local" },
                new { listen = "127.0.0.1", port = checkPort ?? 0, protocol = "http", tag = "diagnostic" }
            }.Take(checkPort.HasValue ? 2 : 1).Cast<object>().Concat(AiDesktop.Listeners(desktopDomains ?? domains)),
            outbounds = new object[] { new { protocol = "blackhole", tag = "deny" }, profile.Outbound },
            routing = new { domainStrategy = "AsIs", rules = RoutingRules(domains,checkPort.HasValue) }
        });

    // Remove only tagged entries from older versions, preserving the original bytes.
    internal static bool CleanLegacyHosts(string path) => LegacyHosts.CleanLegacyHosts(path);
}
