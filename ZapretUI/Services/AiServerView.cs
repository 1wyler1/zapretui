using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ZapretUI.Services;

// A presentation model only. Neither the key nor its credentials enter WPF bindings.
public sealed class AiServerView : INotifyPropertyChanged
{
    public int Index { get; }
    internal int Source { get; }
    internal bool FromSubscription => Source != 0;
    public string Title { get; }
    public string Protocol { get; }
    public string Details { get; }
    public string Country { get; }
    public ImageSource? Flag { get; }
    public string Latency { get; private set; } = "—";
    public Brush Signal { get; private set; } = Brushes.SlateGray;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal (string Host,int Port) Endpoint { get; }
    internal long LastTest { get; private set; }

    internal AiServerView(AiProfiles.Entry entry, int index)
    {
        Index = index;
        var key = entry.Key.Split('#',2)[0];
        int sep = entry.Label.LastIndexOf("   ·   ",StringComparison.Ordinal);
        string name = sep > 0 ? entry.Label[..sep] : entry.Label;
        Protocol = sep > 0 ? entry.Label[(sep+7)..] : "VPN";
        // Older versions replaced long names with a generic label. Only use the fragment.
        int hash = entry.Key.IndexOf('#');
        if (hash >= 0 && name.StartsWith("Сервер ", StringComparison.Ordinal))
        {
            string original = Uri.UnescapeDataString(entry.Key[(hash+1)..].Replace('+',' ')).Trim();
            if (original.Length is > 90 and <= 512 && !original.Contains("://") && !original.Any(char.IsControl))
                name = original;
        }
        if (name.StartsWith("Сервер ", StringComparison.Ordinal) && int.TryParse(name.AsSpan(7), out int ordinal))
            name = UiText.Get("Сервер ") + ordinal;
        string details = "";
        try
        {
            if (key.StartsWith("ss://", StringComparison.OrdinalIgnoreCase) && !key.Contains('@'))
            {
                string data = key[5..].Split('?',2)[0].Replace('-','+').Replace('_','/');
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(data.PadRight((data.Length+3)/4*4,'=')));
                key = "ss://" + decoded[(decoded.LastIndexOf('@')+1)..];
            }
            var uri = new Uri(key);
            Endpoint = (uri.IdnHost,uri.Port);
            var query = HttpUtility.ParseQueryString(uri.Query);
            var type = query["type"]?.ToLowerInvariant() switch
            {
                "ws" or "websocket" => "WS", "grpc" => "gRPC", "xhttp" or "splithttp" => "XHTTP",
                "httpupgrade" => "HTTPUpgrade", _ => "TCP"
            };
            var security = query["security"]?.ToLowerInvariant() switch
            {
                "tls" => "TLS", "reality" => "REALITY", _ when uri.Scheme == "trojan" => "TLS",
                _ when uri.Scheme == "ss" => "AEAD", _ => "VLESS Encryption"
            };
            details = type + "   ·   " + security;
        }
        catch (Exception) { /* A malformed legacy profile still needs to be removable. */ }
        Source = entry.Source;
        Details = details;
        var match = Regex.Match(name, @"(?:\uD83C[\uDDE6-\uDDFF]){2}");
        string? country = match.Success ? new string([(char)('A'+match.Value[1]-0xDDE6),(char)('A'+match.Value[3]-0xDDE6)])
                                        : FindCountry(name);
        if (country is { Length: 2 })
        {
            Flag = Icon($"{0x1f1e6+country[0]-'A':x}-{0x1f1e6+country[1]-'A':x}");
            if (match.Success && Flag != null) name = name.Remove(match.Index,match.Length).Trim();
        }
        Country = country ?? "";
        Title = string.IsNullOrWhiteSpace(name) ? UiText.Get("Сервер ") + (index+1) : name;
    }

    private static readonly Dictionary<string,string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["USA"]="US",["США"]="US",["AMERICA"]="US",["NEW YORK"]="US",["NYC"]="US",["LAX"]="US",
        ["UK"]="GB",["LONDON"]="GB",["ЛОНДОН"]="GB",["ВЕЛИКОБРИТАНИЯ"]="GB",["АНГЛИЯ"]="GB",
        ["WAW"]="PL",["WARSAW"]="PL",["ВАРШАВА"]="PL",["ПОЛЬША"]="PL",["AMS"]="NL",["AMSTERDAM"]="NL",
        ["АМСТЕРДАМ"]="NL",["ГОЛЛАНДИЯ"]="NL",["НИДЕРЛАНДЫ"]="NL",["FRA"]="DE",["FRANKFURT"]="DE",
        ["ГЕРМАНИЯ"]="DE",["ФРАНКФУРТ"]="DE",["BERLIN"]="DE",["ПАРИЖ"]="FR",["PARIS"]="FR",
        ["ФРАНЦИЯ"]="FR",["ФИНЛЯНДИЯ"]="FI",["HELSINKI"]="FI",["ХЕЛЬСИНКИ"]="FI",["ТУРЦИЯ"]="TR",
        ["ISTANBUL"]="TR",["ШВЕЦИЯ"]="SE",["STOCKHOLM"]="SE",["TOKYO"]="JP",["ЯПОНИЯ"]="JP",
        ["КАЗАХСТАН"]="KZ",["РОССИЯ"]="RU",["MOSCOW"]="RU",["МОСКВА"]="RU",["ШВЕЙЦАРИЯ"]="CH",
        ["ZURICH"]="CH",["DUBAI"]="AE",["ОАЭ"]="AE",["КАНАДА"]="CA",["TORONTO"]="CA",["SPB"]="RU",
        ["RIGA"]="LV",["РИГА"]="LV",["ПРАГА"]="CZ",["PRAGUE"]="CZ",["ЧЕХИЯ"]="CZ",["MADRID"]="ES",
        ["ИСПАНИЯ"]="ES",["ЛАТВИЯ"]="LV",["ЛИТВА"]="LT",["ЭСТОНИЯ"]="EE",["SINGAPORE"]="SG"
    };
    private static readonly Lazy<Dictionary<string,string>> Countries = new(() =>
    {
        var result = new Dictionary<string,string>(Aliases,StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                var region = new RegionInfo(culture.Name);
                if (region.TwoLetterISORegionName.Length!=2) continue;
                result.TryAdd(region.EnglishName,region.TwoLetterISORegionName);
                result.TryAdd(region.DisplayName,region.TwoLetterISORegionName);
            }
            catch (ArgumentException) { }
        }
        return result;
    });

    internal static string? FindCountry(string text)
    {
        var tokens = Regex.Matches(text,@"\p{L}+").Select(m=>m.Value).ToArray();
        for (int length=Math.Min(4,tokens.Length);length>0;length--)
            for (int i=0; i<=tokens.Length-length;i++)
                if (Countries.Value.TryGetValue(string.Join(" ",tokens,i,length),out var country)) return country;
        foreach (string t in tokens)
        {
            var code = t.ToUpperInvariant();
            if (code.Length != 2 || code.Any(c=>c<'A'||c>'Z') || (t!=code && code is "IN" or "IS" or "IT" or "NO" or "TO" or "AT" or "BY")) continue;
            if (CountryCodes.Value.Contains(code) || code=="EU") return code;
        }
        return null;
    }

    private static readonly Lazy<HashSet<string>> CountryCodes = new(() => new(Countries.Value.Values, StringComparer.Ordinal));
    private static readonly Lazy<ZipArchive?> Artwork = new(() =>
    {
        var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/ai/twemoji.dat"));
        return info == null ? null : new ZipArchive(info.Stream,ZipArchiveMode.Read);
    });
    private static readonly Dictionary<string,BitmapImage> Cache = new();
    private static BitmapImage? Icon(string id)
    {
        if (Cache.TryGetValue(id,out var cached)) return cached;
        try
        {
            var entry = Artwork.Value?.GetEntry(id+".png");
            if (entry == null) return null;
            using var input = entry.Open();
            using var stream = new MemoryStream();
            input.CopyTo(stream); stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption=BitmapCacheOption.OnLoad;
            bitmap.StreamSource=stream;
            bitmap.EndInit();bitmap.Freeze();
            return Cache[id]=bitmap;
        }
        catch (Exception) { return null; }
    }

    public static readonly DependencyProperty CaptionProperty = DependencyProperty.RegisterAttached(
        "Caption",typeof(string),typeof(AiServerView),new PropertyMetadata("",CaptionChanged));
    public static string GetCaption(DependencyObject d)=>(string)d.GetValue(CaptionProperty);
    public static void SetCaption(DependencyObject d,string value)=>d.SetValue(CaptionProperty,value);
    private static void CaptionChanged(DependencyObject d,DependencyPropertyChangedEventArgs e)
    {
        var block=(TextBlock)d;
        block.Inlines.Clear();
        var iter=StringInfo.GetTextElementEnumerator(e.NewValue as string ?? "");
        var buffer=new StringBuilder();
        while(iter.MoveNext())
        {
            var element=iter.GetTextElement();
            if (element.Length == 1 && element[0] < 0x2000) { buffer.Append(element); continue; }
            var id = string.Join("-", element.EnumerateRunes().Select(r => r.Value.ToString("x", CultureInfo.InvariantCulture)));
            var image = Icon(id);
            if (image == null && id.Contains("-fe0f")) image = Icon(id.Replace("-fe0f",""));
            if(image==null){buffer.Append(element);continue;}
            if(buffer.Length>0){block.Inlines.Add(new Run(buffer.ToString()));buffer.Clear();}
            block.Inlines.Add(new InlineUIContainer(new Image{ Source=image,Width=15,Height=15,
                Margin=new Thickness(0,0,3,0) }){BaselineAlignment=BaselineAlignment.Center});
        }
        if(buffer.Length>0)block.Inlines.Add(new Run(buffer.ToString()));
    }

    internal int? LatencyMs { get; private set; }

    internal bool Matches(string[] terms) => terms.All(term =>
        Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Protocol.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Details.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        Country.Equals(term, StringComparison.OrdinalIgnoreCase) ||
        (Countries.Value.TryGetValue(term, out var code) && Country == code));

    internal void SetLatency(int? ms, bool pending=false)
    {
        LatencyMs = pending ? null : ms;
        Latency=pending ? "…" : ms.HasValue ? UiText.Format($"{ms} мс") : UiText.Get("н/д");
        var color=pending ? "#8494A5" : ms switch
        {
            null => "#A8B0BB", <150 => "#3DD6A1", <300 => "#F5BE54", _ => "#F47682"
        };
        Signal=new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        LastTest=pending ? 0 : Environment.TickCount64;
        PropertyChanged?.Invoke(this,new(nameof(Latency)));
        PropertyChanged?.Invoke(this,new(nameof(Signal)));
    }

    // A downloaded list must not trigger automatic TCP probes against local services.
    private static bool PublicEndpoint(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (b.Length == 16) return (b[0] & 0xe0) == 0x20;
        return b[0] is not (0 or 10 or 127 or >= 224)
            && !(b[0] == 169 && b[1] == 254)
            && !(b[0] == 172 && b[1] is >= 16 and <= 31)
            && !(b[0] == 192 && b[1] == 168)
            && !(b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    internal static async Task<int?> MeasureAsync((string Host,int Port) endpoint,CancellationToken ct,bool publicOnly=false)
    {
        if(string.IsNullOrEmpty(endpoint.Host)||endpoint.Port is <1 or >65535 || ct.IsCancellationRequested)return null;
        using var timer=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(3500);
        try
        {
            var ips=await Dns.GetHostAddressesAsync(endpoint.Host,timer.Token);
            if (publicOnly) ips = ips.Where(PublicEndpoint).ToArray();
            if (ips.Length == 0) return null;
            using var client=new TcpClient();
            var clock=Stopwatch.StartNew();
            await client.ConnectAsync(ips,endpoint.Port,timer.Token);
            return Math.Max(1,(int)clock.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException or InvalidOperationException)
        { return null; }
    }
}
