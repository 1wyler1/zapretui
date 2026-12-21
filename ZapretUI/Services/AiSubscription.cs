using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Microsoft.Win32;
using System.Text;
using System.Text.Json;

namespace ZapretUI.Services;

internal static class AiSubscription
{
    private const int MaxBytes = 2 * 1024 * 1024;

    internal static Uri Address(string text)
    {
        if (text.Length > 8192 || text.Any(char.IsWhiteSpace) || text.Any(char.IsControl) ||
            text.Contains('\\') || !Uri.TryCreate(text, UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(url.Host) ||
            url.Port < 1 || url.UserInfo.Length > 0 || url.IsLoopback || !NetworkPolicy.PublicHost(url.IdnHost))
            throw new AiServices.ConfigError(UiText.Get("Нужна прямая HTTPS-ссылка на подписку."));
        return new Uri(url.GetLeftPart(UriPartial.Query));
    }

    // Remnawave: https://docs.rw/features/hwid-device-limit/
    // Never send a raw Windows identifier or reuse a pseudonym across providers.
    internal static string DeviceId(Uri url)
    {
        using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var crypto = registry.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        if (!Guid.TryParse(crypto?.GetValue("MachineGuid") as string, out var machine) || machine == Guid.Empty)
            throw new AiServices.ConfigError(UiText.Get("Не удалось определить идентификатор устройства Windows."));
        var scope = Encoding.UTF8.GetBytes("ZapretUI/Subscription/v1/" + url.IdnHost.ToLowerInvariant());
        return Convert.ToHexString(HMACSHA256.HashData(machine.ToByteArray(), scope));
    }

    private static bool Flag(HttpResponseMessage response, string header) =>
        response.Headers.TryGetValues(header, out var values) &&
        values.Any(value => value.Trim() == "1" || string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase));

    internal static async Task<string> LoadAsync(Uri url, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        using var client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            ConnectCallback = NetworkPolicy.Connect, AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All, ConnectTimeout = TimeSpan.FromSeconds(10)
        }) { MaxResponseContentBufferSize = MaxBytes, Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZapretUI/" + GitHubUpdates.Label(GitHubUpdates.Current));
        client.DefaultRequestHeaders.Accept.ParseAdd("text/plain, application/json, */*");
        int redirects = 0;
        bool sentDeviceId = false;
        while (true)
        {
            using var result = await client.GetAsync(url, ct).ConfigureAwait(false);
            // Do not forward either the token or the device ID to a different origin.
            if ((int)result.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                if (result.Headers.Location == null || !Uri.TryCreate(url,result.Headers.Location,out var next) ||
                    next.Scheme != Uri.UriSchemeHttps || next.UserInfo.Length != 0 || next.Authority != url.Authority)
                    throw new AiServices.ConfigError(UiText.Get("Подписка перенаправляет на другой адрес. Вставьте конечную HTTPS-ссылку."));
                if (++redirects > 3)
                    throw new AiServices.ConfigError(UiText.Get("У подписки слишком много перенаправлений."));
                url = next;
                continue;
            }

            // Some panels send HTTP 200 and a dummy VLESS record for a missing HWID.
            bool missing = Flag(result, "x-hwid-not-supported");
            bool limit = Flag(result, "x-hwid-max-devices-reached");
            if (!sentDeviceId && !limit && (missing || (Flag(result, "x-hwid-active") &&
                (result.StatusCode == HttpStatusCode.NotFound || Flag(result, "x-hwid-limit")))))
            {
                client.DefaultRequestHeaders.Add("x-hwid", DeviceId(url));
                client.DefaultRequestHeaders.Add("x-device-os", "Windows");
                sentDeviceId = true;
                continue;
            }
            if (limit || (!missing && Flag(result, "x-hwid-limit")))
                throw new AiServices.ConfigError(UiText.Get("Достигнут лимит устройств VPN. Освободите место в кабинете провайдера и повторите импорт."));
            if (missing)
                throw new AiServices.ConfigError(UiText.Get("Провайдер не принял идентификатор устройства. Проверьте условия подписки."));
            if (result.StatusCode != HttpStatusCode.OK)
                throw new AiServices.ConfigError(UiText.Format($"Подписка вернула HTTP {(int)result.StatusCode}. Проверьте срок действия и доступ."));
            var bytes = await result.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return Decode(new UTF8Encoding(false,true).GetString(bytes));
        }
    }

    internal static string Decode(string raw)
    {
        var text = raw.Trim().TrimStart('\uFEFF').Trim();
        if (text.Length > MaxBytes) throw new AiServices.ConfigError(UiText.Get("Ответ подписки больше 2 МБ."));
        if (text.StartsWith('<')) throw new AiServices.ConfigError(UiText.Get("Сервер вернул веб-страницу. Скопируйте прямую ссылку для VPN-клиента."));
        if (!text.Contains("://") && !text.StartsWith('[') && !text.StartsWith('{'))
        {
            var data = string.Concat(text.Where(c=>!char.IsWhiteSpace(c))).Replace('-','+').Replace('_','/');
            try { text = new UTF8Encoding(false,true).GetString(Convert.FromBase64String(
                data.PadRight((data.Length+3)/4*4,'='))).TrimStart('\uFEFF').Trim(); }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException) { }
        }
        if (text.StartsWith('[') || text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text,new JsonDocumentOptions {MaxDepth=32});
                var result = new List<string>();
                Collect(doc.RootElement,result);
                text = string.Join("\n",result);
            }
            catch (JsonException) { throw new AiServices.ConfigError(UiText.Get("Некорректный JSON подписки. Прежние серверы сохранены.")); }
        }
        var lines = text.Split(['\r','\n'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith('#') && !l.StartsWith("//", StringComparison.Ordinal) && l.Contains("://")).ToArray();
        if (lines.Length == 0)
            throw new AiServices.ConfigError(UiText.Get("В ответе нет поддерживаемых серверов. Нужен список ключей, Base64 или Xray JSON."));
        return string.Join("\n",lines);
    }

    private static JsonElement Prop(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key,out var v) ? v : default;
    private static string Read(JsonElement obj, string key, string fallback = "")
    {
        var v = Prop(obj,key);
        return v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? v.ToString() : fallback;
    }
    private static JsonElement First(JsonElement v) => v.ValueKind==JsonValueKind.Array && v.GetArrayLength()>0 ? v[0] : default;
    private static void Collect(JsonElement obj,List<string> result)
    {
        if (obj.ValueKind == JsonValueKind.Array)
        {
            foreach(var child in obj.EnumerateArray()) Collect(child,result);
            return;
        }
        if (obj.ValueKind == JsonValueKind.String) {result.Add(obj.GetString()!);return;}
        foreach(var field in new[]{"links","profiles","configs","servers"})
            if(Prop(obj,field).ValueKind==JsonValueKind.Array) {Collect(Prop(obj,field),result);return;}
        var outs = Prop(obj,"outbounds");
        if(outs.ValueKind!=JsonValueKind.Array) return;
        foreach(var ob in outs.EnumerateArray())
        {
            string protocol=Read(ob,"protocol").ToLowerInvariant();
            if(protocol is not ("vless" or "trojan" or "shadowsocks")) continue;
            var link=ConvertServer(ob,protocol,Read(obj,"remarks",Read(obj,"name",Read(ob,"tag"))));
            if(link!=null)result.Add(link);
        }
    }

    // Extract client endpoint fields only. Never execute imported routing, listeners, scripts or DNS.
    private static string? ConvertServer(JsonElement ob,string proto,string label)
    {
        var settings=Prop(ob,"settings");
        var node=First(Prop(settings,proto=="vless"?"vnext":"servers"));
        if(node.ValueKind==JsonValueKind.Undefined)node=settings;
        string host=Read(node,"address").Trim('[',']');
        if(Uri.CheckHostName(host)==UriHostNameType.Unknown || !int.TryParse(Read(node,"port"),out int port)
            || port is <1 or >65535)return null;
        if(host.Contains(':'))host="["+host+"]";
        string end="@"+host+":"+port;
        var stream=Prop(ob,"streamSettings");
        string network=Read(stream,"network","tcp").ToLowerInvariant();
        var name="#"+Uri.EscapeDataString(label);
        if(proto=="shadowsocks")
        {
            if(network is not ("tcp" or "raw") || Read(stream,"security","none")!="none")return null;
            string login=Read(node,"method")+":"+Read(node,"password");
            return "ss://"+Convert.ToBase64String(Encoding.UTF8.GetBytes(login))+end+name;
        }
        var user=First(Prop(node,"users"));
        if(user.ValueKind==JsonValueKind.Undefined)user=node;
        var secret=Read(user,proto=="vless"?"id":"password");
        if(secret.Length==0)return null;
        string sec=Read(stream,"security","none");
        var tls=Prop(stream,sec=="reality"?"realitySettings":"tlsSettings");
        if(Prop(tls,"allowInsecure").ValueKind==JsonValueKind.True)return null;
        var transport=Prop(stream,network+"Settings");
        if(network=="tcp"&&transport.ValueKind==JsonValueKind.Undefined)transport=Prop(stream,"rawSettings");
        var q=new Dictionary<string,string>
        {
            ["type"]=network,["security"]=sec,["flow"]=Read(user,"flow"),
            ["encryption"]=Read(user,"encryption"),["sni"]=Read(tls,"serverName"),
            ["fp"]=Read(tls,"fingerprint"),["pbk"]=Read(tls,"publicKey",Read(tls,"password")),
            ["sid"]=Read(tls,"shortId"),["spx"]=Read(tls,"spiderX"),["pqv"]=Read(tls,"mldsa65Verify"),
            ["echConfigList"]=Read(tls,"echConfigList"),["pcs"]=Read(tls,"pinnedPeerCertSha256"),
            ["vcn"]=Read(tls,"verifyPeerCertByName"),["path"]=Read(transport,"path"),
            ["host"]=Read(transport,"host",Read(Prop(transport,"headers"),"Host")),
            ["serviceName"]=Read(transport,"serviceName"),["authority"]=Read(transport,"authority"),
            ["mode"]=Prop(transport,"multiMode").ValueKind==JsonValueKind.True?"multi":Read(transport,"mode")
        };
        var alpn=Prop(tls,"alpn");
        if(alpn.ValueKind==JsonValueKind.Array) q["alpn"]=string.Join(",",alpn.EnumerateArray().Select(a=>a.ToString()));
        if(network is "xhttp" or "splithttp" && transport.ValueKind==JsonValueKind.Object)
        {
            var extra=Prop(transport,"extra");
            q["extra"]=(extra.ValueKind==JsonValueKind.Object ? extra : transport).GetRawText();
        }
        if(network is "tcp" or "raw" && Read(Prop(transport,"header"),"type")=="http")
        {
            var request=Prop(Prop(transport,"header"),"request");
            q["headerType"]="http";
            q["path"]=First(Prop(request,"path")).ToString();
            q["host"]=First(Prop(Prop(request,"headers"),"Host")).ToString();
        }
        return proto+"://"+Uri.EscapeDataString(secret)+end+"?"+string.Join("&",q.Where(p=>p.Value.Length>0)
            .Select(p=>p.Key+"="+Uri.EscapeDataString(p.Value)))+name;
    }
}
