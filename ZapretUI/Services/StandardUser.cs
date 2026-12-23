using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ZapretUI.Services;

// Create a restricted primary token for the same user without changing UAC or compatibility settings.
internal static class StandardUser
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SidAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll",SetLastError=true)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags,
        uint disableCount, ref SidAttributes disable, uint deleteCount, IntPtr delete,
        uint restrictCount, IntPtr restrict, out SafeAccessTokenHandle result);

    [DllImport("advapi32.dll",SetLastError=true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int infoClass,
        ref SidAttributes label, int length);

    [DllImport("advapi32.dll",EntryPoint="SetTokenInformation",ExactSpelling=true,SetLastError=true)]
    private static extern bool SetDefaultDacl(SafeAccessTokenHandle token,int infoClass,
        ref IntPtr acl,int length);

    // A filtered token can inherit an Administrators-only default ACL. CreatePipe
    // then cannot open the second end of the child's own stdin/stdout pipes.
    internal static byte[] ObjectAcl(SecurityIdentifier user)
    {
        const int GenericAll = 0x10000000;
        var acl = new RawAcl(GenericAcl.AclRevision,2);
        foreach (var sid in new[] {user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null)})
            acl.InsertAce(acl.Count,new CommonAce(AceFlags.None,AceQualifier.AccessAllowed,GenericAll,sid,false,null));
        var bytes = new byte[acl.BinaryLength];
        acl.GetBinaryForm(bytes,0);
        return bytes;
    }

    private static void ConfigureObjectAccess(SafeAccessTokenHandle limited,SecurityIdentifier user)
    {
        const int TokenDefaultDacl=6;
        var pin=GCHandle.Alloc(ObjectAcl(user),GCHandleType.Pinned);
        try
        {
            var pointer=pin.AddrOfPinnedObject();
            if(!SetDefaultDacl(limited,TokenDefaultDacl,ref pointer,IntPtr.Size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { pin.Free(); }
    }

    internal static SafeAccessTokenHandle LimitedToken(WindowsIdentity caller)
    {
        const uint DisableMaxPrivilege=1, LuaToken=4, Integrity=0x20;
        const int TokenIntegrityLevel=25;
        var admin=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        var medium=new SecurityIdentifier("S-1-16-8192");
        var bytes=new byte[Math.Max(admin.BinaryLength,medium.BinaryLength)];
        var pin=GCHandle.Alloc(bytes,GCHandleType.Pinned);
        try
        {
            var sid=new SidAttributes { Sid=pin.AddrOfPinnedObject() };
            admin.GetBinaryForm(bytes,0);
            if(!CreateRestrictedToken(caller.AccessToken,DisableMaxPrivilege|LuaToken,1,ref sid,
                0,IntPtr.Zero,0,IntPtr.Zero,out var limited))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                medium.GetBinaryForm(bytes,0);
                sid.Attributes=Integrity;
                if(!SetTokenInformation(limited,TokenIntegrityLevel,ref sid,
                    Marshal.SizeOf<SidAttributes>()+medium.BinaryLength))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                ConfigureObjectAccess(limited,caller.User ?? throw new UnauthorizedAccessException());
                return limited;
            }
            catch { limited.Dispose(); throw; }
        }
        finally { pin.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public IntPtr Reserved,Desktop,Title;
        public uint X,Y,Width,Height,Columns,Rows,Fill,Flags;
        public ushort Show,ReservedSize;
        public IntPtr Data,Input,Output,Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Child
    {
        public IntPtr Process,Thread;
        public uint ProcessId,ThreadId;
    }

    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string image,
        System.Text.StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity,
        bool inheritHandles, uint flags, IntPtr environment, string workingDirectory, ref Startup startup, out Child child);

    internal static void Relaunch(WindowsIdentity caller,bool tray)
    {
        if(caller.IsSystem || caller.User==null || !Environment.UserInteractive) throw new UnauthorizedAccessException();
        string image=Environment.ProcessPath ?? throw new InvalidOperationException();
        var command=new System.Text.StringBuilder('"'+image+'"'+ " --limited" + (tray ? " --tray" : ""));
        using var limited=LimitedToken(caller);
        var startup=new Startup { Size=Marshal.SizeOf<Startup>() };
        if(!CreateProcessAsUserW(limited,image,command,IntPtr.Zero,IntPtr.Zero,false,0,IntPtr.Zero,
                AppContext.BaseDirectory,ref startup,out var child))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using var process=new SafeProcessHandle(child.Process,true);
        using var thread=new SafeWaitHandle(child.Thread,true);
    }
}
