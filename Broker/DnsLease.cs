using Microsoft.Win32;
using System.Text.Json;

namespace ZapretUI.Services;

// Store before writing. Only LocalSystem / administrators can write this service
// key. Do not read a backup, DNS address or adapter selection from the UI folder.
// Active = 0 for backups created before the picker. A plain address is only
// evidence of a partially written DoH setting during a recorded transaction.
internal enum DnsPhase { Active, Applying, Restoring, RestoringFromPartial }
internal sealed record DnsBackup(Guid Adapter, DnsPreset Previous, DnsPreset Applied,
    DnsPhase Phase = DnsPhase.Active)
{
    internal bool Partial(DnsPreset current)
    {
        if (current.Encrypted) return false;
        bool applying = Phase is DnsPhase.Applying or DnsPhase.RestoringFromPartial;
        bool restoring = Phase is DnsPhase.Restoring or DnsPhase.RestoringFromPartial;
        return (applying && Applied.Encrypted && current.Servers == Applied.Servers) ||
               (restoring && Previous.Encrypted && current.Servers == Previous.Servers);
    }
}

internal sealed class DnsLease(Func<DnsProvider, Guid> route, Func<Guid, DnsPreset> read,
    Action<Guid, DnsPreset> write, Func<DnsBackup?> load, Action<DnsBackup?> save, bool encrypted)
{
    internal string? ActiveId { get; private set; }
    private const string Value = "TemporaryDnsV1";
    private const string Path = @"SYSTEM\CurrentControlSet\Services\" + BrokerProtocol.ServiceName;
    private static DnsBackup? Load()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Path) ?? throw new IOException();
        return key.GetValue(Value, null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch
        {
            null => null,
            string json when json.Length <= 32768 =>
                JsonSerializer.Deserialize<DnsBackup>(json) ?? throw new InvalidDataException(),
            _ => throw new InvalidDataException()
        };
    }
    private static void Save(DnsBackup? backup)
    {
        using var key = Registry.LocalMachine.OpenSubKey(Path, writable: true) ?? throw new IOException();
        if (backup == null) key.DeleteValue(Value, false);
        else
        {
            var json = JsonSerializer.Serialize(backup);
            if (json.Length > 32768) throw new InvalidDataException();
            key.SetValue(Value, json, RegistryValueKind.String);
        }
        key.Flush();
    }

    internal static DnsLease SystemLease() => new(DnsAdapter.Current, InterfaceDns.Read, InterfaceDns.Write,
        Load, Save, DnsAdapter.Encrypted);

    internal DnsState Status()
    {
        ActiveId = null;
        try
        {
            var saved = load();
            if (saved == null) return DnsState.Idle;
            DnsPreset current;
            try { current = read(saved.Adapter); }
            catch (ExternalDnsProfileException) { return UnrecognizedProfile(saved); }
            if (current.Same(saved.Applied))
            {
                var provider = current.Encrypted || !encrypted ? current.Provider() : null;
                if (!current.Encrypted) provider ??= DnsCatalog.Custom(current.Servers);
                if (provider == null) return DnsState.RestorePending;
                ActiveId = provider.Id;
                if (saved.Phase != DnsPhase.Active) return DnsState.RestorePending;
                return route(provider) == saved.Adapter ? DnsState.Active : DnsState.PreviousAdapter;
            }
            if (!current.Same(saved.Previous) && saved.Partial(current)) return DnsState.RestorePending;
            save(null);
            return current.Same(saved.Previous) ? DnsState.Idle : DnsState.Changed;
        }
        catch { return DnsState.RestorePending; }
    }

    // A previously verified lease can be superseded by a manual DNS profile.
    // During a native write we cannot tell that from a partial or normalized
    // Windows result. Keep the backup until we can recognize the setting.
    private DnsState UnrecognizedProfile(DnsBackup saved) =>
        saved.Phase == DnsPhase.Active ? ForgetExternalChange() : DnsState.RestorePending;

    private DnsState ForgetExternalChange()
    {
        try { save(null); return DnsState.Changed; }
        catch { return DnsState.RestorePending; }
    }

    internal DnsState Enable(Guid expected, string? id = null)
    {
        if (DnsCatalog.Find(id ?? "cloudflare") is not { } provider) return DnsState.Failed;
        // A duplicate cannot silently downgrade a built-in DoH resolver to UDP.
        if (provider.Custom && DnsCatalog.All.Any(p => p.Address(encrypted) == provider.Udp))
            return DnsState.Failed;
        var preset = DnsPreset.For(provider, encrypted);
        bool saved = false;
        try
        {
            var state = Status();
            if (state != DnsState.Idle) return state;
            if (expected == Guid.Empty || route(provider) != expected) return DnsState.NoAdapter;
            var original = read(expected);
            if (original.Same(preset)) return DnsState.AlreadySet;
            var backup = new DnsBackup(expected, original, preset);
            save(encrypted ? backup with { Phase = DnsPhase.Applying } : backup);
            saved = true;
            if (route(provider) != expected || !read(expected).Same(original))
            {
                save(null);
                return DnsState.Changed;
            }
            write(expected, preset);
            if (read(expected).Same(preset) && route(provider) == expected)
            {
                if (encrypted) save(backup);
                ActiveId = provider.Id;
                return DnsState.Active;
            }
        }
        catch (NotSupportedException) when (!saved) { return DnsState.Unsupported; }
        catch { if (!saved) return DnsState.Failed; }
        // A native call can fail after the setting was written. Inspect it again.
        return Restore() switch
        {
            DnsState.Idle => DnsState.Failed,
            var state => state
        };
    }

    internal DnsState Restore()
    {
        ActiveId = null;
        try
        {
            var saved = load();
            if (saved == null) return DnsState.Idle;
            DnsPreset current;
            try { current = read(saved.Adapter); }
            catch (ExternalDnsProfileException) { return UnrecognizedProfile(saved); }
            if (!current.Same(saved.Previous))
            {
                if (!current.Same(saved.Applied) && !saved.Partial(current)) return ForgetExternalChange();
                if ((saved.Previous.Encrypted || saved.Applied.Encrypted) &&
                    saved.Phase is not (DnsPhase.Restoring or DnsPhase.RestoringFromPartial))
                {
                    // A failed rollback can leave either the partially applied address
                    // or the original address without its encryption settings.
                    var phase = saved.Partial(current) ? DnsPhase.RestoringFromPartial : DnsPhase.Restoring;
                    save(saved with { Phase = phase });
                    if (!read(saved.Adapter).Same(current)) return DnsState.RestorePending;
                }
                write(saved.Adapter, saved.Previous);
                if (!read(saved.Adapter).Same(saved.Previous)) return DnsState.RestorePending;
            }
            save(null);
            return DnsState.Idle;
        }
        catch { return DnsState.RestorePending; }
    }
}
