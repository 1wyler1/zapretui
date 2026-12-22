using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ZapretUI.Services;

// Sends an RFC 8446 TLS 1.3 ClientHello padded to ~1800 bytes so TCP splits it across two segments,
// matching modern Chrome/Edge/Firefox Post-Quantum ClientHello framing. Catches DPI strategies that
// pass .NET's small 1-packet TLS ClientHello but break real browser handshakes or googlevideo.com.
internal static class BrowserTlsProbe
{
    internal const int ClientHelloSize = 1800;

    internal static byte[] BuildClientHello(string host, int targetSize = ClientHelloSize)
    {
        if (!ProbeDns.ValidHost(host)) throw new ArgumentException("Invalid TLS SNI host.", nameof(host));

        using var ext = new MemoryStream(2048);
        void WriteExt(ushort type, ReadOnlySpan<byte> data)
        {
            ext.WriteByte((byte)(type >> 8));
            ext.WriteByte((byte)type);
            ext.WriteByte((byte)(data.Length >> 8));
            ext.WriteByte((byte)data.Length);
            ext.Write(data);
        }

        // 1. SNI (0x0000) placed first so winws2 host/sniext/midsld markers resolve cleanly in segment 1.
        byte[] hostBytes = Encoding.ASCII.GetBytes(host);
        byte[] sni = new byte[5 + hostBytes.Length];
        int listLen = 3 + hostBytes.Length;
        sni[0] = (byte)(listLen >> 8);
        sni[1] = (byte)listLen;
        sni[2] = 0; // host_name
        sni[3] = (byte)(hostBytes.Length >> 8);
        sni[4] = (byte)hostBytes.Length;
        Buffer.BlockCopy(hostBytes, 0, sni, 5, hostBytes.Length);
        WriteExt(0x0000, sni);

        // 2. ec_point_formats (0x000b)
        WriteExt(0x000b, [1, 0]);
        // 3. supported_groups (0x000a): x25519, secp256r1, secp384r1
        WriteExt(0x000a, [0, 6, 0x00, 0x1d, 0x00, 0x17, 0x00, 0x18]);
        // 4. session_ticket (0x0023)
        WriteExt(0x0023, []);
        // 5. signature_algorithms (0x000d)
        WriteExt(0x000d, [0, 16, 0x04, 0x03, 0x08, 0x04, 0x04, 0x01, 0x05, 0x03, 0x08, 0x05, 0x05, 0x01, 0x08, 0x06, 0x06, 0x01]);
        // 6. supported_versions (0x002b): TLS 1.3, TLS 1.2
        WriteExt(0x002b, [4, 0x03, 0x04, 0x03, 0x03]);
        // 7. psk_key_exchange_modes (0x002d): psk_dhe_ke
        WriteExt(0x002d, [1, 1]);
        // 8. key_share (0x0033): x25519 (any 32-byte string is a valid Curve25519 public key)
        byte[] keyShare = new byte[2 + 2 + 2 + 32];
        keyShare[0] = 0; keyShare[1] = 36;
        keyShare[2] = 0; keyShare[3] = 0x1d;
        keyShare[4] = 0; keyShare[5] = 32;
        RandomNumberGenerator.Fill(keyShare.AsSpan(6, 32));
        WriteExt(0x0033, keyShare);
        // 9. ALPN (0x0010): h2, http/1.1
        WriteExt(0x0010, [0, 12, 2, (byte)'h', (byte)'2', 8, (byte)'h', (byte)'t', (byte)'t', (byte)'p', (byte)'/', (byte)'1', (byte)'.', (byte)'1']);

        using var body = new MemoryStream(2048);
        body.Write([0x03, 0x03]); // legacy_version = TLS 1.2
        byte[] random = new byte[32];
        RandomNumberGenerator.Fill(random);
        body.Write(random);
        byte[] sessionId = new byte[32];
        RandomNumberGenerator.Fill(sessionId);
        body.WriteByte(32);
        body.Write(sessionId);
        byte[] ciphers =
        [
            0x13, 0x01, 0x13, 0x02, 0x13, 0x03,
            0xc0, 0x2b, 0xc0, 0x2f, 0xcc, 0xa9, 0xcc, 0xa8
        ];
        body.WriteByte(0);
        body.WriteByte((byte)ciphers.Length);
        body.Write(ciphers);
        body.Write([1, 0]); // legacy_compression_methods = null

        // 10. padding (0x0015) brings the TLS record to targetSize so TCP segments it across 2 packets.
        int currentTotal = 5 + 4 + (int)body.Length + 2 + (int)ext.Length;
        int padLen = targetSize - currentTotal - 4;
        if (padLen > 0) WriteExt(0x0015, new byte[padLen]);

        byte[] extBytes = ext.ToArray();
        body.WriteByte((byte)(extBytes.Length >> 8));
        body.WriteByte((byte)extBytes.Length);
        body.Write(extBytes);
        byte[] ch = body.ToArray();

        int hsLen = 4 + ch.Length;
        byte[] record = new byte[5 + hsLen];
        record[0] = 0x16; // Handshake
        record[1] = 0x03;
        record[2] = 0x01; // legacy record version TLS 1.0
        record[3] = (byte)(hsLen >> 8);
        record[4] = (byte)hsLen;
        record[5] = 0x01; // ClientHello
        record[6] = (byte)(ch.Length >> 16);
        record[7] = (byte)(ch.Length >> 8);
        record[8] = (byte)ch.Length;
        Buffer.BlockCopy(ch, 0, record, 9, ch.Length);
        return record;
    }

    internal static (bool Ok, string? Error) ParseServerReply(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return (false, "EOF");
        if (data[0] == 0x15)
            return (false, data.Length >= 7 && data[1] == 0x03 ? $"TLS Alert {data[6]}" : "TLS Alert");
        if (data[0] == 0x16 && data.Length >= 6 && data[1] == 0x03 && data[2] is >= 0x01 and <= 0x04 && data[5] == 0x02)
        {
            int recLen = (data[3] << 8) | data[4];
            if (recLen >= 40) return (true, null);
        }
        return (false, $"TLS 0x{data[0]:X2}");
    }

    internal static async Task<ProbeResult> ProbeTwiceAsync(string shortName, string host, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var first = await ProbeOnceAsync(shortName, host, 2200, ct).ConfigureAwait(false);
        int remaining = 4200 - (int)clock.ElapsedMilliseconds;
        if (remaining < 200)
            return first.Success ? first with { Unstable = true, Error = UiText.Get("Не хватило времени на повторный замер") } : first;
        var second = await ProbeOnceAsync(shortName, host, Math.Min(2200, remaining), ct).ConfigureAwait(false);
        return StrategyTester.Aggregate(first, second);
    }

    internal static async Task<ProbeResult> ProbeOnceAsync(string shortName, string host, int timeoutMs, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeoutMs);
        var sw = Stopwatch.StartNew();
        try
        {
            var ips = await ProbeDns.ResolveAsync(host, limit.Token).ConfigureAwait(false);
            if (ips.Length == 0)
                return new ProbeResult(shortName, false, 0, SocketError.HostNotFound.ToString());
            return await ProbeEndpointAsync(shortName, host, ips, 443, limit.Token, sw).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return new ProbeResult(shortName, false, 0, UiText.Format($"тайм-аут через {sw.ElapsedMilliseconds} мс"));
        }
        catch (SocketException ex)
        {
            return new ProbeResult(shortName, false, 0, ex.SocketErrorCode.ToString());
        }
        catch (IOException ex)
        {
            string cause = ex.GetBaseException() is SocketException s ? s.SocketErrorCode.ToString() : "IO";
            return new ProbeResult(shortName, false, 0, cause);
        }
        catch (Exception ex)
        {
            return new ProbeResult(shortName, false, 0, ex.Message);
        }
    }

    internal static async Task<ProbeResult> ProbeEndpointAsync(
        string shortName, string sniHost, IPAddress[] addresses, int port, CancellationToken ct, Stopwatch? sw = null)
    {
        sw ??= Stopwatch.StartNew();
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(addresses, port, ct).ConfigureAwait(false);
        using var stream = new NetworkStream(socket, ownsSocket: false);
        byte[] hello = BuildClientHello(sniHost);
        await stream.WriteAsync(hello, ct).ConfigureAwait(false);

        byte[] reply = new byte[64];
        int total = 0;
        while (total < 7)
        {
            int n = await stream.ReadAsync(reply.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
            if (total >= 6 && reply[0] == 0x16) break;
        }
        var (ok, err) = ParseServerReply(reply.AsSpan(0, total));
        return ok
            ? new ProbeResult(shortName, true, (int)sw.ElapsedMilliseconds)
            : new ProbeResult(shortName, false, 0, err);
    }
}
