using System.Net;
using System.Runtime.InteropServices;

namespace ZapretUI.Services;

internal static class ListenerOwner
{
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table,ref int size,bool sorted,int family,int kind,uint reserved);

    internal static bool Owns(int pid,IEnumerable<IPEndPoint> expected)
    {
        var missing = expected.ToHashSet();
        int size = 0;
        // AF_INET, TCP_TABLE_OWNER_PID_LISTENER. MIB_TCPROW_OWNER_PID consists of six DWORDs.
        for (int attempt=0; attempt<3; attempt++)
        {
            IntPtr table = size == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(size);
            try
            {
                uint status = GetExtendedTcpTable(table,ref size,false,2,3,0);
                if (status == 122 && size is >0 and <= 16777216) continue;
                if (status != 0 || table == IntPtr.Zero) return false;
                int count = Marshal.ReadInt32(table);
                if (count < 0 || count > (size-4)/24) return false;
                for (int i=0; i<count; i++)
                {
                    var row = table + 4 + i*24;
                    int port = Marshal.ReadByte(row,8)*256 + Marshal.ReadByte(row,9);
                    var address = new IPAddress((long)(uint)Marshal.ReadInt32(row,4));
                    var endpoint = new IPEndPoint(address,port);
                    if (!missing.Contains(endpoint)) continue;
                    if (Marshal.ReadInt32(row,20) != pid) return false;
                    missing.Remove(endpoint);
                }
                return missing.Count == 0;
            }
            finally { if (table != IntPtr.Zero) Marshal.FreeHGlobal(table); }
        }
        return false;
    }
}
