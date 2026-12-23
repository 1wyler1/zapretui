using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace ZapretUI.Services;

// Only the service directory is trusted. Paths recorded here are compared as strings by
// the service. No service code is loaded or opened from the chosen client directory.
internal static class ClientPackage
{
    private const string Manifest = "client-files.txt";
    private const string Stage = ".client";
    private const string App = "ZapretUI.exe";
    private const string Location = "client-location.txt";
    private static string Home => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    internal static string Folder(string home)
    {
        string marker = Path.Combine(home, Location);
        if (!File.Exists(marker)) return Path.TrimEndingDirectorySeparator(home);
        string value = File.ReadAllText(marker).TrimEnd('\r','\n');
        return Validate(value, home);
    }

    internal static string Validate(string folder, string home)
    {
        if (folder.Length < 4 || !char.IsAsciiLetter(folder[0]) || folder[1..3] != @":\" ||
            folder[2..].Contains(':') || folder.IndexOfAny(['/', '"', '*', '?', '<', '>', '|']) >= 0 ||
            folder.Any(char.IsControl) || folder[3..].Split('\\').Any(p => p == "" || p.EndsWith('.') || p.EndsWith(' ')) ||
            !string.Equals(Path.GetFullPath(folder),folder,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        string service = Path.TrimEndingDirectorySeparator(home) + "\\";
        string target = folder + "\\";
        if (service.StartsWith(target, StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(service, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        return folder;
    }

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    // Build the inventory only from files unpacked by Setup inside the protected directory.
    internal static void Inventory(string home,string? target=null,bool pending=false)
    {
        var stage = Path.Combine(home, Stage);
        var entries = new List<string>();
        foreach (var file in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(stage,file);
            if (relative.Equals("ZapretUI.Service.exe",StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            entries.Add(Hash(file)+"  "+relative);
        }
        if (pending && entries.Any(x=>x[66..] is History or Manifest)) throw new InvalidDataException();
        if (!File.Exists(Path.Combine(stage,App))) throw new InvalidDataException();
        // Upgrades replace the current inventory. Retain only recorded file names
        // and hashes from earlier core versions at this exact client location.
        var old = Array.Empty<string>();
        if (target != null && File.Exists(Path.Combine(home,Manifest)) &&
            target.Equals(Folder(home),StringComparison.OrdinalIgnoreCase))
        {
            var current = entries.Select(x=>x[66..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            old = Files(home).Concat(OlderCore(home))
                .Where(x=>IsVersionedCore(x.Name) && !current.Contains(x.Name))
                .DistinctBy(x=>x.Name,StringComparer.OrdinalIgnoreCase)
                .Select(x=>x.Digest+"  "+x.Name).ToArray();
        }
        if(pending) home=stage;
        File.WriteAllLines(Path.Combine(home,History),old,Encoding.UTF8);
        File.WriteAllLines(Path.Combine(home,Manifest),entries,Encoding.UTF8);
    }

    private const string History="client-core-history.txt";

    private static bool IsVersionedCore(string name) =>
        name.Split('\\') is ["core",var version,_,..] && version.StartsWith('v') &&
        Version.TryParse(version.AsSpan(1),out _);

    private static IEnumerable<(string Name,string Digest)> OlderCore(string home) =>
        File.Exists(Path.Combine(home,History)) ? Files(home,History).Where(x=>IsVersionedCore(x.Name)) : [];

    internal static IEnumerable<(string Name,string Digest)> Files(string home,string manifest=Manifest)
    {
        foreach (var line in File.ReadLines(Path.Combine(home,manifest)))
        {
            if (line.Length < 67 || line[64..66] != "  " || !line[..64].All(char.IsAsciiHexDigit))
                throw new InvalidDataException();
            string relative = line[66..];
            if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Contains('/') ||
                relative.Split('\\').Any(p => p == "" || p.EndsWith('.') || p.EndsWith(' ')))
                throw new InvalidDataException();
            yield return (relative, line[..64]);
        }
    }

    internal static bool IsLegacyLauncher(string folder)
    {
        Validate(folder,Home);
        if (new DriveInfo(folder[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable)) return false;
        string path=Path.Combine(folder,App);
        SafeFiles.Check(path);
        if (!File.Exists(path)) return false;
        var info=FileVersionInfo.GetVersionInfo(path);
        return info.OriginalFilename=="ZapretUI.Launcher.exe" && info.CompanyName=="1wyler1"
            && info.FileVersion=="1.0.0.0";
    }

    private static bool OldClient(string path)
    {
        var version = FileVersionInfo.GetVersionInfo(path);
        return version.ProductName == "ZapretUI" && version.OriginalFilename == "ZapretUI.dll" ||
               version.OriginalFilename == "ZapretUI.Launcher.exe" && version.CompanyName == "1wyler1";
    }

    private static void UserOnly()
    {
        using var id = WindowsIdentity.GetCurrent();
        if (id.IsSystem || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException();
    }

    internal static void Probe(string home,string target)
    {
        UserOnly();
        Validate(target,home);
        if (new DriveInfo(target[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException();
        string exe=Path.Combine(target,App);
        SafeFiles.Check(exe);
        if (Directory.Exists(exe) || File.Exists(exe) && !OldClient(exe)) throw new IOException();
        string existing=target;
        while (!Directory.Exists(existing))
        {
            if (File.Exists(existing)) throw new IOException();
            existing=Path.GetDirectoryName(existing) ?? throw new IOException();
        }
        string probe=Path.Combine(existing,".zapretui-"+Guid.NewGuid().ToString("N")+".tmp");
        using var lease=SafeFiles.Guard(probe);
        if (existing != target)
        {
            // A drive root can allow new subdirectories but disallow loose files.
            Directory.CreateDirectory(probe);
            Directory.Delete(probe);
            return;
        }
        using var stream=new FileStream(probe,FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
    }

    internal static void Install(string home, string target,bool pending=false)
    {
        UserOnly();
        Validate(target,home);
        if (new DriveInfo(target[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException();
        var stage = Path.Combine(home,Stage);
        var files = Files(pending ? stage : home).OrderBy(x => x.Name == App).ToArray();
        if (!files.Any(x=>x.Name == App)) throw new IOException();
        using var lease = SafeFiles.Guard(Path.Combine(target, App));
        var exe = Path.Combine(target,App);
        bool upgrade = File.Exists(exe) && OldClient(exe);
        if (File.Exists(exe) && !upgrade) throw new IOException();
        bool launcher = upgrade && FileVersionInfo.GetVersionInfo(exe).OriginalFilename == "ZapretUI.Launcher.exe";
        var changes = new List<(string Dest,string Temp,string? Backup)>();
        var applied = 0;
        try
        {
            foreach (var (relative, digest) in files)
            {
                var dest = Path.Combine(target,relative);
                using var guard = SafeFiles.Guard(dest);
                bool exists = File.Exists(dest);
                if (exists && Hash(dest) == digest) continue;
                if (exists && (!upgrade || launcher && relative != App) || Directory.Exists(dest)) throw new IOException();
                string temp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
                changes.Add((dest,temp,exists ? temp+".old" : null));
                File.Copy(Path.Combine(stage,relative),temp,false);
                if (Hash(temp) != digest) throw new InvalidDataException();
            }
            foreach (var (dest,temp,backup) in changes)
            {
                using var guard = SafeFiles.Guard(dest);
                if (backup != null) File.Replace(temp,dest,backup);
                else File.Move(temp,dest);
                applied++;
            }
            // Verify even unchanged files before releasing the rollback copies.
            foreach (var (relative,digest) in files)
            {
                var dest=Path.Combine(target,relative);
                using var guard=SafeFiles.Guard(dest);
                if(Hash(dest)!=digest) throw new InvalidDataException();
            }
        }
        catch
        {
            for (int i=applied-1;i>=0;i--)
            {
                var (dest,_,backup) = changes[i];
                using var guard = SafeFiles.Guard(dest);
                if (backup == null) File.Delete(dest);
                else File.Replace(backup,dest,null);
            }
            throw;
        }
        finally
        {
            foreach (var (_,temp,_) in changes) TryDelete(temp);
        }
        foreach (var (_,_,backup) in changes) if (backup != null) TryDelete(backup);
        // Remove only obsolete, hash-matching runtime files of this registered client.
        // Keep the inventory for uninstall retries when a driver is still busy.
        if (pending)
        {
            foreach (var (name,digest) in OlderCore(stage))
            {
                var path=Path.Combine(target,name);
                try
                {
                    RemoveFile(path,digest,0);
                    for(var dir=Path.GetDirectoryName(path)!;dir!=target;dir=Path.GetDirectoryName(dir)!)
                    {
                        SafeFiles.Check(dir);
                        if (!Directory.Exists(dir) || Directory.EnumerateFileSystemEntries(dir).Any()) break;
                        Directory.Delete(dir);
                    }
                }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
    }

    private static void RemoveFile(string path, string digest, long deadline, bool checkOnly=false)
    {
        while (true)
        {
            try
            {
                SafeFiles.Check(path);
                if (!File.Exists(path)) return;
                using var guard = SafeFiles.Guard(path);
                if (Hash(path) == digest)
                {
                    if (checkOnly) SafeFiles.CheckDeletable(path);
                    else File.Delete(path);
                }
                return;
            }
            catch(IOException error) when (((error.HResult & 0xffff) is 32 or 33 ||
                error.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 32 or 33 })
                && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(125);
            }
        }
    }

    internal static void Remove(string home,string target)
    {
        UserOnly();
        Validate(target,home);
        SafeFiles.Check(target);
        if (!Directory.Exists(target)) return;
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries=Files(home).Concat(OlderCore(home)).ToArray();
        if (!entries.Any(x=>x.Name==App)) throw new InvalidDataException();
        // Catch existing locks before deleting the launcher, uninstall link or any
        // other file. Recheck the digest while removing in case a file changed.
        var deadline = Environment.TickCount64 + 4000;
        foreach(var (relative,digest) in entries)
            RemoveFile(Path.Combine(target,relative),digest,deadline,true);
        Exception? failure = null;
        foreach (var (relative,digest) in entries)
        {
            string path = Path.Combine(target,relative);
            try
            {
                RemoveFile(path,digest,deadline);
                for(var d=Path.GetDirectoryName(path)!;d!=target;d=Path.GetDirectoryName(d)!)
                    folders.Add(d);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failure ??= error;
            }
        }
        foreach (var folder in folders.OrderByDescending(x=>x.Length))
        {
            try
            {
                SafeFiles.Check(folder);
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failure ??= error;
            }
        }
        if (failure != null) throw new IOException("Client cleanup incomplete",failure);
    }

    // Keep both phases synchronous. An already-elevated installer may not
    // have a standard Explorer instance to delegate the deployment to.
    internal static int Run(string[] args)
    {
        if(args is not ["--probe-client" or "--deploy-client",var target]) return 1;
        bool deploying=args[0]=="--deploy-client";
        void Execute()
        {
            if(deploying) Install(Home,target,pending:true);
            else Probe(Home,target);
        }
        using var caller=WindowsIdentity.GetCurrent();
        if(caller.IsSystem || caller.User==null) return 1;
        if(new WindowsPrincipal(caller).IsInRole(WindowsBuiltInRole.Administrator))
        {
            if(deploying) SafeFiles.RequireProtected(Environment.ProcessPath!);
            using var token=StandardUser.LimitedToken(caller);
            WindowsIdentity.RunImpersonated(token,Execute);
        }
        else Execute();
        return 0;
    }
}
