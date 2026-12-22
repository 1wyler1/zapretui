using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ZapretUI.Services;

// The uninstaller runs elevated. Never use its unrestricted token to access
// the external client. Restrict only this synchronous thread, not the service.
internal static class ClientCleanup
{
    internal const int Busy=10, Denied=11, InvalidInventory=12, NoUser=13, Incomplete=14;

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

    private static SafeAccessTokenHandle LimitedToken(WindowsIdentity caller)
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
            medium.GetBinaryForm(bytes,0);
            sid.Attributes=Integrity;
            if(SetTokenInformation(limited,TokenIntegrityLevel,ref sid,
                Marshal.SizeOf<SidAttributes>()+medium.BinaryLength)) return limited;
            int error=Marshal.GetLastWin32Error();
            limited.Dispose();
            throw new Win32Exception(error);
        }
        finally { pin.Free(); }
    }

    internal static int RemoveRegistered(string home)
    {
        try
        {
            string target=ClientPackage.Folder(home);
            if(target.Equals(Path.TrimEndingDirectorySeparator(home),StringComparison.OrdinalIgnoreCase)) return 0;
            using var caller=WindowsIdentity.GetCurrent();
            if(caller.IsSystem || caller.User==null) return NoUser;
            if(new WindowsPrincipal(caller).IsInRole(WindowsBuiltInRole.Administrator))
            {
                SafeFiles.RequireProtected(Environment.ProcessPath!);
                using var limited=LimitedToken(caller);
                WindowsIdentity.RunImpersonated(limited,()=>ClientPackage.Remove(home,target));
            }
            else ClientPackage.Remove(home,target);
            return 0;
        }
        catch(InvalidDataException) { return InvalidInventory; }
        catch(Win32Exception) { return NoUser; }
        catch(UnauthorizedAccessException) { return Denied; }
        catch(IOException e)
        {
            var cause=e.GetBaseException();
            int code=cause is Win32Exception win ? win.NativeErrorCode : cause.HResult & 0xffff;
            if(cause is UnauthorizedAccessException || code==5) return Denied;
            return code is 32 or 33 ? Busy : Incomplete;
        }
    }
}
