using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace ZapretUI.Services;

internal static class BrokerClient
{
    private static readonly object Gate=new();
    private static NamedPipeClientStream? _connection;

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle handle,out int session);

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern SafePipeHandle CreateFileW(string path,PipeAccessRights rights,int share,
        IntPtr security,int creation,int flags,IntPtr template);

    // GENERIC_WRITE also requests CreateNewInstance. Only request data/ACL access.
    internal static NamedPipeClientStream Connect(string name)
    {
        long until=Environment.TickCount64+1500;
        while(true)
        {
            var handle=CreateFileW(@"\\.\pipe\"+name,PipeAccessRights.ReadWrite|PipeAccessRights.Synchronize,
                0,IntPtr.Zero,3,0x40000000|0x100000|0x10000,IntPtr.Zero);
            if(!handle.IsInvalid)
            {
                try {return new NamedPipeClientStream(PipeDirection.InOut,true,true,handle);}
                catch {handle.Dispose();throw;}
            }
            int error=Marshal.GetLastWin32Error();
            handle.Dispose();
            if(error is not (2 or 231) || Environment.TickCount64>=until) throw new IOException("Service unavailable");
            Thread.Sleep(50);
        }
    }

    internal static bool TrustedServer(NamedPipeClientStream pipe) =>
        GetNamedPipeServerSessionId(pipe.SafePipeHandle,out int session) && session==0 &&
        pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
        owner.IsWellKnown(WellKnownSidType.LocalSystemSid);

    internal static BrokerReply Call(BrokerRequest request)
    {
        lock(Gate)
        {
            try
            {
                if(_connection==null)
                {
                    _connection=Connect(BrokerProtocol.PipeName);
                    if(!TrustedServer(_connection)) throw new UnauthorizedAccessException();
                }
                // The service owns the adapter startup deadline. Allow it to tear down
                // its child and report the failure without dropping the shared pipe.
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(
                    request.Action is Operation.TunnelStart or Operation.AppRouterStart ? 21 : 15));
                BrokerProtocol.Send(_connection,request,timeout.Token).GetAwaiter().GetResult();
                return BrokerProtocol.Read<BrokerReply>(_connection,timeout.Token).GetAwaiter().GetResult();
            }
            catch(Exception ex)
            {
                _connection?.Dispose();
                _connection=null;
                throw new IOException(UiText.English
                    ? "Cannot connect to ZapretUI.Network. Check the Windows service or reinstall ZapretUI."
                    : "Нет связи со службой ZapretUI.Network. Проверьте службу Windows или переустановите ZapretUI.",ex);
            }
        }
    }

    internal static bool Ready()
    {
        try { return Call(new(Operation.Status)).Error==null; }
        catch(IOException) { return false; }
    }

    internal static bool ApplyDesktop(string[] domains,int pid)
    {
        var result=Call(new(Operation.Desktop,OpenAI:AiDesktop.HasOpenAI(domains),Xray:pid));
        if(result.Error!=null) throw new AiServices.ConfigError(result.Error);
        return true;
    }

    internal static void ClearDesktop()
    {
        var result=Call(new(Operation.ClearDesktop));
        if(result.Error!=null) throw new AiServices.ConfigError(result.Error);
    }

    internal static void Close()
    {
        lock(Gate) { _connection?.Dispose(); _connection=null; }
    }
}
