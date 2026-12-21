using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZapretUI.Services;

internal sealed record AppRelease(string Version, long Size, string Sha256, string Notes)
{
    // Signed along with the legacy Notes field. Older clients ignore this property.
    public Dictionary<string, string>? History { get; init; }
}

internal sealed class GitHubUpdates
{
    internal const string PublicKey = "RUNTMSAAAACr4L3stTh/Pl3T+ebQ2VGqJL1dQU6w4xrYg/Kx3lNBWJIHmL2SX30QIS5eP/CvHM7KeL68UmSf508Qe9JCbnvs";
    private const string Releases = "https://github.com/1wyler1/zapretui/releases/";
    private static readonly HttpClient Client = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
    { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 32768 };
    internal static readonly Version Current = new(typeof(GitHubUpdates).Assembly.GetName().Version!.ToString(3));
    internal static string Label(Version v) => v.ToString(v.Build > 0 ? 3 : 2);
    // 1.0.45 was shipped between 1.0.4 and 1.0.5. Old clients use numeric
    // comparison and derive their asset URL from the signed Version field.
    internal static Version PublicVersion(Version v) =>
        v is {Major:1, Minor:0, Build:>=50 and <=89, Revision:-1} ? new Version(1,0,v.Build-45) : v;
    internal static int Compare(Version a, Version b)
    {
        static Version Order(Version v) => v is { Major: 1, Minor: 0, Build: 45 }
            ? new Version(1,0,4,1) : v;
        return Order(a).CompareTo(Order(b));
    }

    internal static bool ReleaseHost(Uri uri) => uri.IsAbsoluteUri && uri.Scheme=="https" &&
        uri.IsDefaultPort && uri.UserInfo.Length==0 &&
        uri.IdnHost is "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    private static async Task<HttpResponseMessage> Fetch(string url,HttpCompletionOption option,CancellationToken ct)
    {
        var next = new Uri(url);
        for (int i=0; i<=6 && ReleaseHost(next); i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,next);
            req.Headers.CacheControl = new() { NoCache = true };
            var response = await Client.SendAsync(req,option,ct).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
            {
                if (response.Headers.Location is not { } location) break;
                next = new Uri(next,location);
            }
        }
        throw new InvalidDataException();
    }

    private static string UpdateRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"1wyler1","ZapretUI","updates");
    internal static void CleanUp()
    {
        try
        {
            if (!Directory.Exists(UpdateRoot)) return;
            SafeFiles.Check(UpdateRoot);
            foreach (var dir in Directory.EnumerateDirectories(UpdateRoot))
            {
                if (!Guid.TryParseExact(Path.GetFileName(dir),"N",out _)) continue;
                SafeFiles.Check(dir);
                string file=Path.Combine(dir,"ZapretUI-Setup.exe");
                SafeFiles.Check(file);
                Discard(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed record Envelope(byte[] Data, byte[] Signature);

    internal static AppRelease? Verify(byte[] json, Version current, string key = PublicKey)
    {
        if (json.Length > 32768) throw new InvalidDataException();
        var envelope = JsonSerializer.Deserialize<Envelope>(json) ?? throw new InvalidDataException();
        using var cng = CngKey.Import(Convert.FromBase64String(key), CngKeyBlobFormat.EccPublicBlob);
        using var verifier = new ECDsaCng(cng);
        if (envelope.Data == null || envelope.Signature?.Length != 64 ||
            !verifier.VerifyData(envelope.Data, envelope.Signature, HashAlgorithmName.SHA256))
            throw new CryptographicException();
        var r = JsonSerializer.Deserialize<AppRelease>(envelope.Data) ?? throw new InvalidDataException();
        if (!Version.TryParse(r.Version, out var v) || v.Build < 0 || v.Revision != -1 || v.ToString() != r.Version ||
            r.Size is < 1 or > 268435456 || r.Sha256?.Length != 64 || !r.Sha256.All(Uri.IsHexDigit) ||
            r.Notes == null || r.Notes.Length > 4000) throw new InvalidDataException();
        return Compare(PublicVersion(v),current)>0 ? r : null;
    }

    internal static async Task<AppRelease?> Check(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(18));
        using var response = await Fetch(Releases+"latest/download/update.json",HttpCompletionOption.ResponseContentRead,deadline.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new FileNotFoundException(UiText.Get("В последнем релизе ещё нет файла update.json."));
        response.EnsureSuccessStatusCode();
        return Verify(await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false), Current);
    }

    internal static async Task CopyVerified(Stream input, Stream output, AppRelease r, IProgress<int> progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long received = 0;
        int previous = -1;
        int n;
        while ((n = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            received += n;
            if (received > r.Size) throw new InvalidDataException();
            hash.AppendData(buffer, 0, n);
            await output.WriteAsync(buffer.AsMemory(0,n), token).ConfigureAwait(false);
            int pct = (int)(received*100/r.Size);
            if (pct != previous) progress.Report(previous = pct);
        }
        if (received != r.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(r.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }

    // Keep an exclusive writer until verification, then recheck under a read lock held through process creation.
    internal static async Task<string> Download(AppRelease r, IProgress<int> progress, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        using var response = await Fetch(Releases+"download/v"+r.Version+"/ZapretUI-Setup.exe",
            HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long size && size != r.Size) throw new InvalidDataException();
        using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        var folder = Path.Combine(UpdateRoot,Guid.NewGuid().ToString("N"));
        using var lease = SafeFiles.Guard(Path.Combine(folder,"ZapretUI-Setup.exe"));
        SafeFiles.Check(UpdateRoot);
        SafeFiles.Check(folder);
        var path = Path.Combine(folder,"ZapretUI-Setup.exe");
        try
        {
            await using var target = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true);
            await CopyVerified(input,target,r,progress,deadline.Token).ConfigureAwait(false);
            return path;
        }
        catch { Discard(path); throw; }
    }

    internal static void Discard(string path)
    {
        try { File.Delete(path); Directory.Delete(Path.GetDirectoryName(path)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
