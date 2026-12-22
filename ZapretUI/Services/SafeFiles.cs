using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.AccessControl;
using System.Security.Principal;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

namespace ZapretUI.Services;

internal sealed class SafeFiles : IDisposable
{
    private readonly List<SafeFileHandle> _parents = new();

    private const uint ListDirectory = 1, ReadControl = 0x20000, ReadAttributes = 0x80;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const int GenericWriteOrAll = 0x50000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public FileAttributes Attributes;
        public FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    private static extern SafeFileHandle CreateFileW(string path,uint access,FileShare share,IntPtr security,
        FileMode disposition,uint flags,IntPtr template);

    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file,out HandleInfo info);

    [DllImport("advapi32.dll", ExactSpelling=true)]
    private static extern uint GetSecurityInfo(SafeFileHandle file,ResourceType type,SecurityInfos info,
        IntPtr owner,IntPtr group,IntPtr dacl,IntPtr sacl,out IntPtr descriptor);

    [DllImport("advapi32.dll", ExactSpelling=true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32.dll", ExactSpelling=true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static IOException FileError(int code) =>
        new(UiText.English ? "Cannot verify file or directory." : "Не удалось проверить файл или папку.",new Win32Exception(code));

    private static void RejectLink(FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint)!=0)
            throw new IOException(UiText.English ? "Unexpected file system link." : "Вместо файла или папки обнаружена ссылка.");
    }

    private static void CheckExisting(string name)
    {
        try { RejectLink(File.GetAttributes(name)); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static void Check(string path)
    {
        for (string? name=Path.GetFullPath(path); name!=null; name=Path.GetDirectoryName(name))
            CheckExisting(name);
    }

    // Check the opened object. A second lookup by path could describe another object.
    private static SafeFileHandle Open(string path,uint access,FileShare share,FileMode mode,
        bool? directory,bool singleLink=false)
    {
        var handle=CreateFileW(path,access,share,IntPtr.Zero,mode,
            OpenReparsePoint | (directory==false ? 0 : BackupSemantics),IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle,out var info))
                throw FileError(Marshal.GetLastWin32Error());
            RejectLink(info.Attributes);
            if (directory.HasValue && directory.Value!=info.Attributes.HasFlag(FileAttributes.Directory) ||
                singleLink && info.Links!=1) throw new IOException("Unexpected file type or link count.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    // Access 0 only queries metadata and does not pin the directory against renames.
    private void PinParents(string path,bool protectedPath)
    {
        var chain=new Stack<string>();
        for (var dir=Directory.GetParent(path); dir?.Parent!=null; dir=dir.Parent) chain.Push(dir.FullName);
        foreach (string parent in chain)
        {
            if (!protectedPath && !Directory.Exists(parent)) Directory.CreateDirectory(parent);
            var handle=Open(parent,ListDirectory | (protectedPath ? ReadControl : 0u),
                FileShare.ReadWrite,FileMode.Open,true);
            _parents.Add(handle);
            if (protectedPath) CheckAcl(handle);
        }
    }

    internal static SafeFiles Guard(string file)
    {
        var lease=new SafeFiles();
        try
        {
            string full=Path.GetFullPath(file);
            lease.PinParents(full,false);
            CheckExisting(full);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal static void CheckDeletable(string path)
    {
        const uint DeleteAccess=0x10000;
        using var file=Open(path,DeleteAccess|ReadAttributes,FileShare.ReadWrite|FileShare.Delete,FileMode.Open,false);
        if ((File.GetAttributes(path)&FileAttributes.ReadOnly)!=0) throw new UnauthorizedAccessException();
    }

    // The lease on the parent does not protect an individual file from replacement.
    internal static SafeFileHandle LockFile(string path) =>
        Open(path,GenericRead|GenericWrite,FileShare.None,FileMode.OpenOrCreate,false,singleLink:true);

    internal static byte[] Read(string file,int max)
    {
        Check(file);
        using var handle=Open(file,GenericRead,FileShare.Read,FileMode.Open,false);
        using var input=new FileStream(handle,FileAccess.Read);
        if (input.Length > max) throw new IOException(UiText.English ? "File too large." : "Слишком большой файл.");
        var bytes=new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    internal static void Create(string file, byte[] data)
    {
        using var stream=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        stream.Write(data);
    }

    internal static void RequireProtected(string path)
    {
        var full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(full)==null || full.StartsWith(@"\\",StringComparison.Ordinal))
            throw new IOException("Expected a local path below the drive root.");
        using var lease=new SafeFiles();
        lease.PinParents(full,true);
        using var target=Open(full,ReadControl|ReadAttributes,FileShare.ReadWrite,FileMode.Open,null);
        CheckAcl(target);
    }

    private static void CheckAcl(SafeFileHandle handle)
    {
        uint status=GetSecurityInfo(handle,ResourceType.FileObject,SecurityInfos.Owner|SecurityInfos.DiscretionaryAcl,
            IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,out var descriptor);
        if(status!=0 || descriptor==IntPtr.Zero) throw FileError((int)status);
        try
        {
            var bytes=new byte[checked((int)GetSecurityDescriptorLength(descriptor))];
            Marshal.Copy(descriptor,bytes,0,bytes.Length);
            if(!ProtectedAcl(new RawSecurityDescriptor(bytes,0)))
                throw new IOException(UiText.English ? "Install ZapretUI in Program Files first." : "Сначала установите ZapretUI в Program Files.");
        }
        finally { LocalFree(descriptor); }
    }

    internal static bool ProtectedAcl(RawSecurityDescriptor acl)
    {
        static bool Trusted(SecurityIdentifier? id) => id?.Value is "S-1-5-18" or "S-1-5-32-544" or
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        const int unsafeRights = GenericWriteOrAll | (int)(FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);
        if(!Trusted(acl.Owner) || acl.DiscretionaryAcl==null) return false;
        foreach(GenericAce entry in acl.DiscretionaryAcl)
        {
            if((entry.AceFlags & AceFlags.InheritOnly)!=0) continue;
            if(entry is not QualifiedAce ace) return false;
            if(ace.AceQualifier==AceQualifier.AccessAllowed && (ace.AccessMask & unsafeRights)!=0 &&
                !Trusted(ace.SecurityIdentifier)) return false;
        }
        return true;
    }

    public void Dispose()
    {
        for(int i=_parents.Count-1;i>=0;i--) _parents[i].Dispose();
        _parents.Clear();
    }
}
