using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ZapretUI.Services;

// Empty Servers means automatic DNS, not the addresses in the current DHCP lease.
// Keep the original backup format. For encrypted presets the address identifies
// a unique, compiled-in template. Never infer it from text supplied by the UI.
internal sealed record DnsPreset(string Servers, bool Encrypted = false)
{
    internal static DnsPreset For(DnsProvider provider, bool encrypted) =>
        new(provider.Address(encrypted), provider.UseHttps(encrypted));

    internal DnsProvider? Provider() =>
        DnsCatalog.All.SingleOrDefault(p => p.Address(Encrypted) == Servers);

    internal bool Same(DnsPreset other) => this == other;
}

internal sealed class ExternalDnsProfileException : NotSupportedException { }

internal static class InterfaceDns
{
    internal static bool EncryptedSupported => DnsAdapter.Encrypted;

    private const ulong NameServer = 0x0002, Doh = 0x1000, EnableDoh = 0x0002;
    private const uint DohProperty = 1;

    // netioapi.h DNS_INTERFACE_SETTINGS3. The prefix through ProfileNameServer
    // is DNS_INTERFACE_SETTINGS (v1). Win32 ULONG is 32 bits, even on x64.
    [StructLayout(LayoutKind.Sequential)]
    private struct Settings
    {
        internal uint Version;
        internal ulong Flags;
        internal IntPtr Domain, NameServer, SearchList;
        internal uint RegistrationEnabled, RegisterAdapterName, EnableLlmnr, QueryAdapterName;
        internal IntPtr ProfileNameServer;
        internal uint DisableUnconstrainedQueries;
        internal IntPtr SupplementalSearchList;
        internal uint Count;
        internal IntPtr Properties;
        internal uint ProfileCount;
        internal IntPtr ProfileProperties;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Property
    {
        internal uint Version, ServerIndex, Type;
        internal IntPtr Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Https
    {
        internal IntPtr Template;
        internal ulong Flags;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetInterfaceDnsSettings(Guid id, ref Settings settings);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SetInterfaceDnsSettings(Guid id, in Settings settings);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeInterfaceDnsSettings(ref Settings settings);

    private static Settings ForAdapter(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException(nameof(id));
        if (!DnsAdapter.Supported) throw new PlatformNotSupportedException();
        return new Settings { Version = EncryptedSupported ? 3u : 1u };
    }

    private static string Normalize(string servers)
    {
        if (servers.Length > 1024) throw new InvalidDataException();
        if (servers.Length == 0) return "";
        var parts = servers.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(s => !IPAddress.TryParse(s, out var ip) ||
            ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != s))
            throw new InvalidDataException();
        return string.Join(",", parts);
    }

    internal static DnsPreset Read(Guid id)
    {
        var settings = ForAdapter(id);
        uint error = GetInterfaceDnsSettings(id, ref settings);
        if (error != 0) throw new Win32Exception((int)error);
        try
        {
            if (!string.IsNullOrEmpty(Marshal.PtrToStringUni(settings.ProfileNameServer)) || settings.ProfileCount != 0)
                throw new ExternalDnsProfileException();
            var servers = Normalize(Marshal.PtrToStringUni(settings.NameServer) ?? "");
            if (settings.Count == 0) return new DnsPreset(servers);

            if (settings.Count != 1 || settings.Properties == IntPtr.Zero)
                throw new ExternalDnsProfileException();
            var property = Marshal.PtrToStructure<Property>(settings.Properties);
            if (property.Version != 1 || property.ServerIndex != 0 || property.Type != DohProperty ||
                property.Value == IntPtr.Zero) throw new ExternalDnsProfileException();
            var https = Marshal.PtrToStructure<Https>(property.Value);
            return ReadEncrypted(servers, https.Flags, Marshal.PtrToStringUni(https.Template));
        }
        finally { FreeInterfaceDnsSettings(ref settings); }
    }

    internal static DnsPreset ReadEncrypted(string servers, ulong flags, string? template)
    {
        var preset = new DnsPreset(servers, true);
        if (flags != EnableDoh || preset.Provider() is not { } provider || provider.Template != template)
            throw new ExternalDnsProfileException();
        return preset;
    }

    internal static void Write(Guid id, DnsPreset preset)
    {
        var settings = ForAdapter(id);
        var provider = preset.Encrypted ? preset.Provider() : null;
        if (preset.Servers == null || Normalize(preset.Servers) != preset.Servers ||
            preset.Encrypted && (!EncryptedSupported || provider == null))
            throw new InvalidDataException();

        // Set only IPv4 server addresses and per-server encryption. Don't touch
        // the adapter's search list, registration, profile DNS, IPv6 or suffixes.
        settings.Flags = NameServer;
        if (EncryptedSupported && preset.Servers.Length != 0) settings.Flags |= Doh;
        IntPtr template = IntPtr.Zero, value = IntPtr.Zero;
        try
        {
            settings.NameServer = Marshal.StringToHGlobalUni(preset.Servers);
            if (provider != null)
            {
                template = Marshal.StringToHGlobalUni(provider.Template);
                value = Marshal.AllocHGlobal(Marshal.SizeOf<Https>());
                Marshal.StructureToPtr(new Https { Template = template, Flags = EnableDoh }, value, false);
                settings.Count = 1;
                settings.Properties = Marshal.AllocHGlobal(Marshal.SizeOf<Property>());
                Marshal.StructureToPtr(new Property { Version = 1, Type = DohProperty, Value = value },
                    settings.Properties, false);
            }
            uint error = SetInterfaceDnsSettings(id, in settings);
            if (error != 0) throw new Win32Exception((int)error);
        }
        finally
        {
            Marshal.FreeHGlobal(settings.Properties);
            Marshal.FreeHGlobal(value);
            Marshal.FreeHGlobal(template);
            Marshal.FreeHGlobal(settings.NameServer);
        }
    }
}
