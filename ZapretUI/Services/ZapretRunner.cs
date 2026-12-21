using System.IO;
using System.Text;

namespace ZapretUI.Services;

public sealed class ZapretRunner : RunnerPaths, IDisposable
{
    private readonly object _sync=new();
    private readonly string _installRoot;
    private bool _imported;
    private readonly System.Threading.Timer _monitor;
    private int _pid;
    private int? _exitCode;
    private bool _disposed;
    public bool IsRunning => Volatile.Read(ref _pid)>0;
    public int? CurrentPid => Volatile.Read(ref _pid) is >0 and var pid ? pid : null;
    public string? LastError {get;private set;}
    internal const int DllInitializationFailed=unchecked((int)0xC0000142);
    public event Action<string>? LogReceived;
    public event Action<bool>? StateChanged;

    public ZapretRunner() : this(AppContext.BaseDirectory,Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"1wyler1","ZapretUI","lists")) {}
    internal ZapretRunner(string root,string? lists=null):base(root, lists??Path.Combine(root,"core","lists"))
    {
        _installRoot=root;
        _imported=lists==null || File.Exists(Path.Combine(UserListsDir,".migrated"));
        _monitor=new System.Threading.Timer(_=>Refresh(),null,Timeout.Infinite,Timeout.Infinite);
    }

    private void EmitLog(string line)=>LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {line}");

    private bool Request(BrokerRequest command)
    {
        bool was=IsRunning;
        try
        {
            var reply=BrokerClient.Call(command);
            _exitCode=reply.Exit;
            foreach(var line in reply.Logs??[]) LogReceived?.Invoke(line);
            if(reply.Error!=null) throw new IOException(reply.Error);
            Volatile.Write(ref _pid,reply.Pid);
        }
        catch(IOException ex)
        {
            LastError=ex.Message;
            EmitLog("[!] "+LastError);
            Volatile.Write(ref _pid,0);
        }
        if(was!=IsRunning) StateChanged?.Invoke(IsRunning);
        if(!_disposed) _monitor.Change(IsRunning?1500:Timeout.Infinite,Timeout.Infinite);
        return IsRunning;
    }

    private void Refresh()
    {
        lock(_sync)
            if(!_disposed && IsRunning) Request(new(Operation.Status));
    }

    internal async Task<bool> StartForTestAsync(StrategyItem item,bool game,bool telegram,CancellationToken ct)
    {
        for(int attempt=0; ;attempt++)
        {
            ct.ThrowIfCancellationRequested();
            bool started=await Task.Run(()=>Start(item,game,telegram),ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if(started || attempt!=0 || _exitCode!=DllInitializationFailed) return started;
            await Task.Delay(650,ct).ConfigureAwait(false);
        }
    }

    public bool Start(StrategyItem item,bool game,bool telegram=true)
    {
        lock(_sync)
        {
            if(_disposed) return false;
            Stop();
            LastError=null;
            _exitCode=null;
            try
            {
                EnsureUserLists();
                byte[][] data=BrokerProtocol.ListNames.Select(name=>
                    SafeFiles.Read(Path.Combine(UserListsDir,name),BrokerProtocol.ListLimit)).ToArray();
                return Request(new(Operation.Start,item.ShortCode,item.Plan,game,telegram,data));
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {
                LastError=ex.Message;
                EmitLog("[!] "+ex.Message);
                return false;
            }
        }
    }

    public void Stop()
    {
        lock(_sync) if(IsRunning) Request(new(Operation.Stop));
    }

    public void Dispose()
    {
        lock(_sync)
        {
            if(_disposed) return;
            _disposed=true;
            _monitor.Dispose();
            Stop();
        }
    }

    // Read the previous path only from the installer marker, in the standard user's process.
    // Only the three well-known text lists are eligible for migration.
    private string LegacyLists()
    {
        string marker=Path.Combine(_installRoot,"previous-install.txt");
        if (!File.Exists(marker)) return Path.Combine(_installRoot,"core","lists");
        string source=Encoding.UTF8.GetString(SafeFiles.Read(marker,16384)).TrimStart('\uFEFF').TrimEnd('\r','\n');
        if (!Path.IsPathFullyQualified(source) || source.Length<4 || source[1]!=':' ||
            !char.IsAsciiLetter(source[0]) || source[2]!='\\' || source.AsSpan(2).Contains(':') ||
            source.Any(char.IsControl) || source.Contains('"') || source.Contains('/') ||
            !string.Equals(Path.GetFullPath(source),source,StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(source[..3]).DriveType!=DriveType.Fixed)
            throw new IOException("Invalid previous installation folder.");
        var folder=Path.Combine(source,"core","lists");
        SafeFiles.Check(folder);
        return folder;
    }

    internal void EnsureUserLists()
    {
        using var lease = SafeFiles.Guard(Path.Combine(UserListsDir,"list-general-user.txt"));
        var userFiles = BrokerProtocol.ListNames;
        var sourceFolder=_imported ? null : LegacyLists();

        foreach (string fileName in userFiles)
        {
            string path = Path.Combine(UserListsDir, fileName);
            if (!File.Exists(path))
            {
                var legacy=sourceFolder==null ? null : Path.Combine(sourceFolder,fileName);
                if(legacy!=null && File.Exists(legacy))
                {
                    var data=SafeFiles.Read(legacy,BrokerProtocol.ListLimit);
                    SafeFiles.Create(path,data);
                    NormalizeLegacyList(path);
                    continue;
                }
                SafeFiles.Create(path,[]);
                EmitLog(UiText.Format($"[ИНФО] Создан пустой пользовательский список: {fileName}"));
            }
            else NormalizeLegacyList(path);
        }
        if(!_imported) { SafeFiles.Create(Path.Combine(UserListsDir,".migrated"),[]); _imported=true; }
    }

    // The native host list reader treats a UTF-8 BOM as part of the first domain.
    private static void NormalizeLegacyList(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException(UiText.English ? "Unexpected user list link." : "Вместо списка обнаружена ссылка.");
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> prefix = stackalloc byte[3];
        if (source.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false) != prefix.Length ||
            !prefix.SequenceEqual(Encoding.UTF8.Preamble)) return;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                source.CopyTo(output);
            source.Dispose(); // Windows cannot replace an open destination.
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

}
