using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZapretUI.Services;

// A distinct operation prevents an older 1.1.4 service from silently installing a
// system-wide adapter when the new client requests only per-application routing.
internal enum Operation { Status = 1, Start, Stop, Desktop, ClearDesktop, DnsStatus, DnsEnable, DnsRestore, TunnelStart, TunnelStop, TunnelStatus, AppRouterStart }
internal enum DnsState { Idle, Active, AlreadySet, NoAdapter, Changed, Failed, RestorePending, Unsupported, PreviousAdapter }
internal sealed record BrokerRequest(Operation Action, string? Code=null, AdaptivePlan? Plan=null,
    bool Game=false, bool Telegram=false, byte[][]? Lists=null, bool OpenAI=false, bool Gemini=false, int Xray=0,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? DnsId=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] TunnelRequest? Tunnel=null);
internal sealed record BrokerReply(int Pid=0, string? Error=null, int? Exit=null, string[]? Logs=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DnsState? Dns=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? DnsId=null);

internal static class BrokerProtocol
{
    internal const string ServiceName="ZapretUI.Network";
    internal static string ExitEvent(int pid) => $@"Local\ZapretUI.8F4E2C91.Exit.{pid}";
    internal static string PipeName => "ZapretUI.Network." + typeof(BrokerProtocol).Assembly.GetName().Version!.ToString(3);
    internal static readonly string[] ListNames=["list-general-user.txt","list-exclude-user.txt","ipset-exclude-user.txt"];
    internal const int ListLimit=2*1024*1024;
    private static readonly JsonSerializerOptions Options = new() {
        MaxDepth=6, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow };
    private static int Limit<T>() => typeof(T)==typeof(BrokerRequest) ? 4*ListLimit+4096 : 65536;

    internal static async Task Send<T>(Stream stream, T value, CancellationToken ct)
    {
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(value,Options);
        if (bytes.Length>Limit<T>()) throw new InvalidDataException();
        var size=new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size,bytes.Length);
        await stream.WriteAsync(size,ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes,ct).ConfigureAwait(false);
    }

    internal static async Task<T> Read<T>(Stream stream, CancellationToken ct)
    {
        byte[] size=new byte[4];
        // No deadline between commands. A partial frame must complete promptly.
        await stream.ReadExactlyAsync(size,ct).ConfigureAwait(false);
        int length=BinaryPrimitives.ReadInt32LittleEndian(size);
        if(length<=0 || length>Limit<T>()) throw new InvalidDataException();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var bytes=new byte[length];
        await stream.ReadExactlyAsync(bytes,timeout.Token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes,Options) ?? throw new InvalidDataException();
    }

    internal static StrategyItem Resolve(BrokerRequest request)
    {
        if(request.Action!=Operation.Start || request.Lists is not { Length:3 }) throw new InvalidDataException();
        var items=StrategyStore.Load();
        var strategy=request.Plan==null ? items.SingleOrDefault(s=>s.ShortCode==request.Code)
            : request.Code=="A1" ? StrategyStore.Restore(request.Plan,items) : null;
        if(strategy==null) throw new InvalidDataException();
        foreach(var list in request.Lists)
        {
            if(list==null || list.Length>ListLimit) throw new InvalidDataException();
            var text=new UTF8Encoding(false,true).GetString(list);
            if(text.Any(c=>char.IsControl(c) && c is not ('\r' or '\n' or '\t'))) throw new InvalidDataException();
            using var reader=new StringReader(text);
            while(reader.ReadLine() is { } line)
                if(line.Length>1024) throw new InvalidDataException();
        }
        return strategy;
    }
}
