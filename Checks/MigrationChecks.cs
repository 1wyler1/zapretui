using System.IO;
using ZapretUI.Services;

internal static class MigrationChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var temp = Directory.CreateTempSubdirectory("ZapretUI-migration-");
        try
        {
            string r = Path.Combine(temp.FullName, "roaming");
            string l = Path.Combine(temp.FullName, "local");
            UserDataPaths.Migrate(r, l);
            check(!Directory.Exists(r) && !Directory.Exists(l), "clean install");
            var oldR = Directory.CreateDirectory(Path.Combine(r, UserDataPaths.PreviousFolder)).FullName;
            var oldL = Directory.CreateDirectory(Path.Combine(l, UserDataPaths.PreviousFolder)).FullName;
            string settings = Path.Combine(r, "1wyler1", "settings.json");
            string db = Path.Combine(l, "1wyler1", "ai-profiles.dat");
            string route = Path.Combine(l, "1wyler1", "ai-route.json");
            File.WriteAllText(Path.Combine(oldR, "settings.json"), "{}");
            File.WriteAllText(Path.Combine(oldL, "ai-route.json"), "fixture");
            File.WriteAllText(Path.Combine(oldL, "unrelated.txt"), "leave");
            byte[] data = [1, 0, 255, 8];
            File.WriteAllBytes(Path.Combine(oldL, "ai-profiles.dat"), data);
            UserDataPaths.Migrate(r, l);
            check(File.ReadAllText(settings) == "{}", "roaming settings");
            check(File.ReadAllBytes(db).SequenceEqual(data), "encrypted profiles unchanged");
            check(File.ReadAllText(route) == "fixture" && !File.Exists(Path.Combine(oldL, "ai-route.json")), "single recovery record");
            check(!File.Exists(Path.Combine(l, "1wyler1", "unrelated.txt")), "only known data migrated");
            File.Delete(db);
            File.Delete(route);
            File.WriteAllText(settings, "new");
            UserDataPaths.Migrate(r, l);
            check(!File.Exists(db) && !File.Exists(route), "deleted data stays deleted");
            check(File.ReadAllText(settings) == "new", "new settings preserved");
            string other = Directory.CreateDirectory(Path.Combine(temp.FullName, "other")).FullName;
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(other, UserDataPaths.PreviousFolder)).FullName, "settings.json"), "old");
            var existing = Path.Combine(Directory.CreateDirectory(Path.Combine(other, "1wyler1")).FullName, "settings.json");
            File.WriteAllText(existing, "current");
            UserDataPaths.Migrate(other, other);
            check(File.ReadAllText(existing) == "current", "existing destination takes priority");
        }
        finally { temp.Delete(true); }
    }
}
