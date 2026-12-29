using System.IO;
using System.Security.Cryptography;

namespace ZapretUI.Services;

internal sealed class RuntimeIntegrity : IDisposable
{
    private readonly List<FileStream> _locks = new();

    internal static RuntimeIntegrity Verify(string core, bool includeVpn = false)
    {
        var result = new RuntimeIntegrity();
        try
        {
            using var manifest = new StreamReader(typeof(RuntimeIntegrity).Assembly
                .GetManifestResourceStream("ZapretUI.runtime.sha256") ?? throw new InvalidDataException());
            const string appRouter = "bin/" + VpnTunnel.AppBinary;
            bool routerVerified = false;
            while (manifest.ReadLine() is { } line)
            {
                string relative = line[66..];
                // The strategy engine doesn't load the separate VPN helper, even
                // though it lives beside WinDivert so it can share the same DLL.
                if (!includeVpn && (relative.StartsWith("ai/", StringComparison.Ordinal) || relative == appRouter)) continue;
                string path = Path.Combine(core,relative);
                SafeFiles.Check(path);
                var input = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
                result._locks.Add(input);
                if (!Convert.ToHexString(SHA256.HashData(input)).Equals(line[..64],StringComparison.Ordinal))
                    throw new InvalidDataException(relative);
                if (relative == appRouter) routerVerified = true;
            }
            if (result._locks.Count < 43 || (includeVpn && !routerVerified)) throw new InvalidDataException();
            return result;
        }
        catch (Exception ex)
        {
            result.Dispose();
            throw new IOException(UiText.English ? "Core verification failed. Reinstall ZapretUI." :
                "Не удалось проверить файлы движка. Переустановите ZapretUI.",ex);
        }
    }

    public void Dispose()
    {
        foreach(var file in _locks) file.Dispose();
        _locks.Clear();
    }
}
