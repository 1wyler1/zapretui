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
                using var limited=StandardUser.LimitedToken(caller);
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
