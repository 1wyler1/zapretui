using System.Buffers;
using System.IO;

namespace ZapretUI.Services;

// The PAC resolver and the browser's subsequent request can see different
// DNS answers. Resolve these two page hosts once, inside the local listener.
internal static class YouTubePage
{
    private static readonly string[] Names = ["youtube.com", "www.youtube.com"];
    internal static bool Allowed(string host) => Names.Contains(host, StringComparer.Ordinal);

    internal static string PacRule(int port, string[]? exclusions)
    {
        if (port <= 0) return "";
        var matches = Names.Where(name => exclusions?.Contains(name, StringComparer.OrdinalIgnoreCase) != true)
            .Select(name => "host==='" + name + "'");
        string allowed = string.Join("||", matches);
        if (allowed.Length == 0) return "";
        return "if((" + allowed + ")&&/^https:/i.test(url))return 'PROXY 127.0.0.1:" + port + "; DIRECT';";
    }

    // This tunnel also carries short service replies, idle HTTP/2 sessions and
    // navigation. Never apply the first-frame or video-server retry heuristics.
    internal static async Task ForwardAsync(Stream browser, Stream server, ReadOnlyMemory<byte> extra,
        CancellationTokenSource life, TimeSpan idle)
    {
        var ct = life.Token;
        if (!extra.IsEmpty) await server.WriteAsync(extra, ct).ConfigureAwait(false);
        async Task CopyAsync(Stream input, Stream output)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(32768);
            try
            {
                while (true)
                {
                    int count = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (count == 0) return;
                    life.CancelAfter(idle);
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        var up = CopyAsync(browser, server);
        var down = CopyAsync(server, browser);
        await Task.WhenAny(up, down).ConfigureAwait(false);
        life.Cancel();
        await Task.WhenAll(up, down).ConfigureAwait(false);
    }
}
