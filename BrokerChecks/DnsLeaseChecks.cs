using System.ServiceProcess;
using System.Text.Json;
using ZapretUI.Services;

internal static class DnsLeaseChecks
{
    private static readonly Guid A = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid B = new("22222222-2222-2222-2222-222222222222");
    private static readonly DnsPreset Manual = new("192.0.2.11,192.0.2.10");
    private static readonly DnsPreset Other = new("198.51.100.17");

    // Only in-memory delegates. Recreating Lease simulates a restart with the
    // previous serialized backup and the current state of both fake adapters.
    private sealed class Fixture(bool encrypted = true)
    {
        internal readonly DnsPreset Target = DnsPreset.For(DnsCatalog.Find("cloudflare")!, encrypted);
        internal readonly List<string> Routes = [];
        internal Guid Route = A;
        internal readonly Dictionary<Guid,DnsPreset> Dns = new() { [A] = Manual, [B] = Other };
        internal readonly List<(Guid Id, DnsPreset Value)> Writes = [];
        internal readonly List<string> Events = [];
        internal string? Json;
        internal DnsBackup? Backup => Json == null ? null : JsonSerializer.Deserialize<DnsBackup>(Json);
        internal Action? AfterBackup, BeforeRead, AfterWrite;
        internal bool FailSave, FailClear, FailWrite, IgnoreWrite;

        internal DnsLease Lease() => new(
            provider => { Routes.Add(provider.Id); return Route; },
            id =>
            {
                Events.Add("read");
                BeforeRead?.Invoke();
                return Dns[id];
            },
            (id, value) =>
            {
                Events.Add("write");
                Writes.Add((id, value));
                if (FailWrite) throw new IOException();
                if (!IgnoreWrite) Dns[id] = value;
                AfterWrite?.Invoke();
            },
            () => Backup,
            backup =>
            {
                Events.Add(backup == null ? "clear" : "save");
                if (backup == null ? FailClear : FailSave) throw new IOException();
                Json = backup == null ? null : JsonSerializer.Serialize(backup);
                if (backup != null) AfterBackup?.Invoke();
            }, encrypted);
    }

    private static void CheckProviders(Action<bool,string> check)
    {
        foreach (string id in new[] {"", "custom", "CLOUDFLARE", "8.8.8.8", "google ", "https://dns.invalid"})
        {
            var invalid = new Fixture();
            check(invalid.Lease().Enable(A, id) == DnsState.Failed && invalid.Events.Count == 0 &&
                invalid.Routes.Count == 0, "DNS requires an exact catalog ID");
        }

        foreach (var provider in DnsCatalog.All)
        {
            check(InterfaceDns.ReadEncrypted(provider.HttpsIp, 2, provider.Template) ==
                DnsPreset.For(provider,true), "recognize exact HTTPS profile " + provider.Id);
            foreach (var (ip, flags, url) in new (string, ulong, string)[]
            {
                (provider.HttpsIp, 2, provider.Template + "/other"),
                (provider.HttpsIp, 6, provider.Template),
                ("192.0.2.33", 2, provider.Template)
            })
            {
                try { InterfaceDns.ReadEncrypted(ip, flags, url); check(false,"foreign encrypted DNS accepted"); }
                catch (ExternalDnsProfileException) { check(true,"foreign encrypted profile rejected"); }
            }

            foreach (bool encrypted in new[] {false,true})
            {
                var f = new Fixture(encrypted);
                var lease = f.Lease();
                var preset = DnsPreset.For(provider,encrypted);
                check(lease.Enable(A,provider.Id) == DnsState.Active && lease.ActiveId == provider.Id &&
                    f.Dns[A] == preset && f.Routes.Count == 3 && f.Routes.All(id => id == provider.Id),
                    "DNS route lookup and application for " + provider.Id);
                var alternate = DnsCatalog.All.First(p => p != provider);
                var restart = f.Lease();
                check(restart.Enable(A,alternate.Id) == DnsState.Active && restart.ActiveId == provider.Id &&
                    f.Writes.Count == 1 && f.Dns[A] == preset, "DNS switch requires explicit restore");
                f.Route = B;
                check(restart.Status() == DnsState.PreviousAdapter && restart.ActiveId == provider.Id &&
                    f.Routes.All(id => id == provider.Id), "DNS status follows the current lease");
                f.Route = A;
                check(restart.Restore() == DnsState.Idle && restart.ActiveId == null && f.Dns[A] == Manual &&
                    restart.Enable(A, alternate.Id) == DnsState.Active && restart.ActiveId == alternate.Id &&
                    f.Dns[A] == DnsPreset.For(alternate, encrypted) && restart.Restore() == DnsState.Idle &&
                    f.Dns[A] == Manual, "DNS explicit restore before changing providers");
            }
        }

        foreach (bool encrypted in new[] { false, true })
        {
            var legacy = new Fixture(encrypted);
            legacy.Dns[A] = legacy.Target;
            legacy.Json = JsonSerializer.Serialize(new { Adapter = A, Previous = Manual, Applied = legacy.Target });
            var lease = legacy.Lease();
            check(lease.Status() == DnsState.Active && lease.ActiveId == "cloudflare" &&
                lease.Restore() == DnsState.Idle && legacy.Dns[A] == Manual, "pre-picker backup compatible");
        }
    }

    private static void CheckPartialWrites(Action<bool,string> check)
    {
        var provider = DnsCatalog.Find("google")!;
        var target = DnsPreset.For(provider,true);
        var plain = new DnsPreset(target.Servers);
        foreach (bool fail in new[] {false,true})
        {
            var f = new Fixture();
            f.AfterWrite = () =>
            {
                f.AfterWrite = null;
                f.Dns[A] = plain;
                if (fail) throw new IOException();
            };
            check(f.Lease().Enable(A, provider.Id) == DnsState.Failed && f.Dns[A] == Manual &&
                f.Backup == null && f.Writes.Count == 2, "DNS partial DoH activation recovered");
        }

        var interrupted = new Fixture();
        interrupted.Json = JsonSerializer.Serialize(new DnsBackup(A, Manual, target, DnsPhase.Applying));
        interrupted.Dns[A] = plain;
        check(interrupted.Lease().Status() == DnsState.RestorePending && interrupted.Backup != null &&
            interrupted.Lease().Restore() == DnsState.Idle && interrupted.Dns[A] == Manual,
            "DNS crash after address write and before HTTPS confirmation");
        var twice = new Fixture();
        twice.Dns[A] = twice.Target;
        twice.AfterWrite = () => { twice.AfterWrite = null; twice.Dns[A] = plain; twice.FailWrite = true; };
        check(twice.Lease().Enable(A,provider.Id) == DnsState.RestorePending &&
            twice.Backup?.Phase == DnsPhase.RestoringFromPartial && twice.Dns[A] == plain,
            "DNS rollback failure keeps both partial addresses recoverable");
        twice.FailWrite = false;
        check(twice.Lease().Status() == DnsState.RestorePending && twice.Lease().Restore() == DnsState.Idle &&
            twice.Dns[A] == twice.Target && twice.Backup == null, "DNS repeated partial recovery after restart");
        var foreign = new Fixture();
        foreign.AfterWrite = () => foreign.Dns[A] = Other;
        check(foreign.Lease().Enable(A,provider.Id) == DnsState.Changed && foreign.Dns[A] == Other &&
            foreign.Writes.Count == 1, "DNS unrelated manual edit during application is preserved");

        var manual = new Fixture();
        check(manual.Lease().Enable(A,provider.Id) == DnsState.Active, "DNS committed setup");
        manual.Dns[A] = plain;
        check(manual.Lease().Restore() == DnsState.Changed && manual.Dns[A] == plain &&
            manual.Writes.Count == 1, "DNS manual encryption change after commit is preserved");

        var restore = new Fixture();
        restore.Dns[A] = target;
        check(restore.Lease().Enable(A) == DnsState.Active, "DNS original is another known DoH profile");
        restore.AfterWrite = () => { restore.AfterWrite = null; restore.Dns[A] = plain; };
        check(restore.Lease().Restore() == DnsState.RestorePending && restore.Backup?.Phase == DnsPhase.Restoring &&
            restore.Lease().Restore() == DnsState.Idle && restore.Dns[A] == target && restore.Json == null,
            "DNS recovery re-applies original encrypted properties after partial restoration");
    }

    private static void CheckAmbiguousProfile(Action<bool,string> check)
    {
        foreach (bool restore in new[] {false,true})
        {
            var t = new Fixture();
            if (restore) check(t.Lease().Enable(A) == DnsState.Active, "DNS restore setup");
            t.AfterWrite = () => t.BeforeRead = () => throw new ExternalDnsProfileException();
            var result = restore ? t.Lease().Restore() : t.Lease().Enable(A);
            var phase = restore ? DnsPhase.Restoring : DnsPhase.Applying;
            check(result == DnsState.RestorePending && t.Backup?.Phase == phase &&
                  t.Lease().Status() == DnsState.RestorePending && t.Lease().Restore() == DnsState.RestorePending &&
                  t.Backup?.Previous == Manual, "unrecognized native result cannot delete in-flight backup");
            int attempts = t.Writes.Count;
            t.BeforeRead = t.AfterWrite = null;
            t.Dns[A] = Manual;
            check(t.Lease().Restore() == DnsState.Idle && t.Backup == null && t.Writes.Count == attempts,
                "manual recovery allows setup to proceed with no further DNS writes");
        }
    }

    private static void CheckSetupRecovery(Action<bool,string> check)
    {
        foreach (var initial in new[]{ ServiceControllerStatus.Running, ServiceControllerStatus.Stopped,
                                      ServiceControllerStatus.StopPending })
        foreach (var state in new[]{ DnsState.Idle, DnsState.Changed, DnsState.RestorePending })
        foreach (bool failRestart in new[]{ false, true })
        {
            var calls = new List<string>();
            int code = ServiceSetup.StopAndRecoverDns(initial, () => calls.Add("stop"), () => calls.Add("wait"),
                () => { calls.Add("restore"); return state; },
                () => { calls.Add("start"); if (failRestart) throw new IOException(); });
            var expected = new List<string>();
            if (initial == ServiceControllerStatus.Running) expected.Add("stop");
            if (initial != ServiceControllerStatus.Stopped) expected.Add("wait");
            expected.Add("restore");
            int result = 0;
            if (state == DnsState.RestorePending)
            {
                result = 7;
                if (initial == ServiceControllerStatus.Running)
                {
                    expected.Add("start");
                    result = failRestart ? 6 : 5;
                }
            }
            check(calls.SequenceEqual(expected) && code == result,
                $"DNS setup {initial}/{state} preserves prior service state on failure, code {result}");
        }
    }

    internal static void Run(Action<bool,string> check)
    {
        foreach (bool encrypted in new[] { false, true })
        foreach (var previous in new[] { new DnsPreset(""), Manual, new DnsPreset("1.1.1.1") })
        {
            var f = new Fixture(encrypted);
            f.Dns[A] = previous;
            var lease = f.Lease();
            check(lease.Status() == DnsState.Idle && lease.Enable(A) == DnsState.Active,
                "DNS enable automatic/static and plain-to-encrypted");
            check(f.Backup == new DnsBackup(A, previous, f.Target) && f.Dns[A] == f.Target &&
                f.Events.SequenceEqual(encrypted ? ["read","save","read","write","read","save"] :
                    ["read","save","read","write","read"]),
                "DNS persisted before modification and verified afterwards");
            check(lease.Enable(A) == DnsState.Active && f.Writes.Count == 1 &&
                f.Backup?.Previous == previous, "DNS repeated enable preserves the initial backup");
            f.Events.Clear();
            check(f.Lease().Restore() == DnsState.Idle && f.Backup == null &&
                f.Events.SequenceEqual(encrypted ? ["read","save","read","write","read","clear"] :
                    ["read","write","read","clear"]) &&
                f.Writes.SequenceEqual([(A, f.Target), (A, previous)]) && f.Dns[A] == previous,
                "DNS restart restores exact prior state and clears only after verification");
            check(lease.Restore() == DnsState.Idle && f.Writes.Count == 2, "DNS restore idempotent");
        }

        CheckProviders(check);
        CheckPartialWrites(check);
        CheckAmbiguousProfile(check);
        CheckSetupRecovery(check);
        foreach (bool https in new[] { false, true })
        {
            var local = new Fixture(https);
            var id = "ip:192.168.1.10";
            check(local.Lease().Enable(A, id) == DnsState.Active &&
                local.Dns[A] == new DnsPreset("192.168.1.10"), "custom DNS stays plain IPv4");
            var restarted = local.Lease();
            check(restarted.Status() == DnsState.Active && restarted.ActiveId == id,
                "service recognizes the custom DNS after restart");
            check(restarted.Restore() == DnsState.Idle && local.Json == null && local.Dns[A] == Manual,
                "restore after custom DNS");
            check(local.Lease().Enable(A,"ip:9.9.9.9") == DnsState.Failed && local.Json == null,
                "do not duplicate a built-in resolver as plaintext");
        }

        var t = new Fixture();
        t.Dns[A] = t.Target;
        check(t.Lease().Enable(A) == DnsState.AlreadySet && t.Lease().Restore() == DnsState.Idle &&
            t.Backup == null && t.Writes.Count == 0, "DNS existing preset is not owned");
        t = new Fixture { Route = B };
        check(t.Lease().Enable(Guid.Empty) == DnsState.NoAdapter && t.Lease().Enable(A) == DnsState.NoAdapter &&
            t.Events.Count == 0, "DNS invalid or stale adapter rejected before access");

        t = new Fixture { FailSave = true };
        check(t.Lease().Enable(A) == DnsState.Failed && t.Backup == null && t.Writes.Count == 0,
            "DNS backup failure prevents write");
        t = new Fixture { BeforeRead = () => throw new IOException() };
        check(t.Lease().Enable(A) == DnsState.Failed && t.Events.SequenceEqual(["read"]),
            "DNS unreadable initial state prevents mutation");
        t.BeforeRead = () => throw new NotSupportedException();
        check(t.Lease().Enable(A) == DnsState.Unsupported && t.Writes.Count == 0,
            "DNS unsupported existing profile left alone");
        t = new Fixture { Json = "{" };
        check(t.Lease().Enable(A) == DnsState.RestorePending && t.Lease().Restore() == DnsState.RestorePending &&
            t.Json == "{" && t.Events.Count == 0, "DNS unreadable backup blocks mutation");

        t = new Fixture();
        t.AfterBackup = () => t.Route = B;
        check(t.Lease().Enable(A) == DnsState.Changed && t.Writes.Count == 0 && t.Backup == null,
            "DNS route changed before write");
        t = new Fixture();
        t.AfterBackup = () => t.Dns[A] = Other;
        check(t.Lease().Enable(A) == DnsState.Changed && t.Writes.Count == 0 && t.Dns[A] == Other &&
            t.Backup == null, "DNS concurrent manual edit before write");
        t = new Fixture();
        t.AfterWrite = () => t.Route = B;
        check(t.Lease().Enable(A) == DnsState.Failed && t.Backup == null &&
            t.Writes.SequenceEqual([(A,t.Target),(A,Manual)]) && t.Dns[B] == Other,
            "DNS route changed after write rolls back only the original adapter");

        foreach (bool silent in new[] { false, true })
        {
            t = new Fixture { FailWrite = !silent, IgnoreWrite = silent };
            check(t.Lease().Enable(A) == DnsState.Failed && t.Backup == null &&
                t.Dns[A] == Manual && t.Writes.Count == 1, "DNS failed or ignored native write");
        }
        t = new Fixture();
        t.AfterWrite = () => { t.AfterWrite = null; throw new IOException(); };
        check(t.Lease().Enable(A) == DnsState.Failed && t.Backup == null &&
            t.Writes.SequenceEqual([(A,t.Target),(A,Manual)]) && t.Dns[A] == Manual,
            "DNS native error after mutation still restores");

        t = new Fixture();
        t.AfterWrite = () => t.BeforeRead = () => throw new IOException();
        check(t.Lease().Enable(A) == DnsState.RestorePending && t.Backup?.Previous == Manual &&
            t.Writes.Count == 1, "DNS lost read access retains recovery data");
        t.BeforeRead = t.AfterWrite = null;
        t.Route = B;
        t.FailWrite = true;
        check(t.Lease().Restore() == DnsState.RestorePending && t.Backup?.Adapter == A,
            "DNS failed restoration retains original adapter");
        t.FailWrite = false;
        t.IgnoreWrite = true;
        check(t.Lease().Restore() == DnsState.RestorePending && t.Backup?.Previous == Manual,
            "DNS ignored restoration retains backup");
        t.IgnoreWrite = false;
        t.FailClear = true;
        check(t.Lease().Restore() == DnsState.RestorePending && t.Dns[A] == Manual && t.Backup != null,
            "DNS restored before backup deletion error");
        t.FailClear = false;
        int attempts = t.Writes.Count;
        check(t.Lease().Restore() == DnsState.Idle && t.Backup == null && t.Writes.Count == attempts &&
            t.Writes.All(w => w.Id == A) && t.Dns[B] == Other, "DNS restart after restoration only clears backup");

        t = new Fixture();
        check(t.Lease().Enable(A) == DnsState.Active, "DNS switch adapter setup");
        t.Route = B;
        check(t.Lease().Status() == DnsState.PreviousAdapter &&
            t.Lease().Enable(B) == DnsState.PreviousAdapter && t.Backup?.Adapter == A &&
            t.Writes.Count == 1 && t.Dns[B] == Other, "DNS active on previous adapter only");
        check(t.Lease().Restore() == DnsState.Idle && t.Dns[A] == Manual && t.Dns[B] == Other &&
            t.Lease().Enable(B) == DnsState.Active && t.Lease().Restore() == DnsState.Idle &&
            t.Writes.SequenceEqual([(A,t.Target),(A,Manual),(B,t.Target),(B,Other)]),
            "DNS leases do not carry previous settings across adapter changes");

        t = new Fixture();
        check(t.Lease().Enable(A) == DnsState.Active, "DNS unsupported restoration setup");
        t.BeforeRead = () => throw new PlatformNotSupportedException();
        check(t.Lease().Restore() == DnsState.RestorePending && t.Lease().Status() == DnsState.RestorePending &&
            t.Backup?.Previous == Manual, "DNS reader failure cannot discard the backup");
        t.BeforeRead = null;
        t.AfterWrite = () => throw new NotSupportedException();
        check(t.Lease().Restore() == DnsState.RestorePending && t.Backup?.Previous == Manual,
            "DNS write exception still preserves recovery data");
        foreach (bool viaStatus in new[] { false, true })
        foreach (bool foreignDoh in new[] { false, true })
        {
            t = new Fixture();
            check(t.Lease().Enable(A) == DnsState.Active, "DNS manual edit setup");
            t.Dns[A] = Other;
            if (foreignDoh) t.BeforeRead = () => throw new ExternalDnsProfileException();
            check((viaStatus ? t.Lease().Status() : t.Lease().Restore()) == DnsState.Changed &&
                t.Lease().Restore() == DnsState.Idle && t.Writes.Count == 1 && t.Backup == null &&
                t.Dns[A] == Other, "DNS manual change survives status, restore and restart");
        }
    }
}
