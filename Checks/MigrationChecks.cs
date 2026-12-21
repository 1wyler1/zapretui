using System.IO;
using ZapretUI.Services;

internal static class MigrationChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var temp = Directory.CreateTempSubdirectory("ZapretUI-migration-");
        try
        {
            var items = StrategyStore.Load();
            foreach (string legacy in new[] { "M1 · Мегабит (AutoTTL + HostFakeSplit)", "M2 · Мегабит (SynData + WSize + Disorder)", "M2 · Мегабит (Deep MultiDisorder)" })
            {
                var current = items.Single(i => i.Name == StrategyStore.UpgradeName(legacy));
                check(current.ShortCode == legacy[..2] && current.LogName == current.Name, "legacy selection " + legacy[..2]);
            }
            check(items.All(i => !i.LogName.Contains("Мегабит") && !i.Details.Contains("Мегабит")), "current strategy labels");
            string root = Path.Combine(temp.FullName,"old setup");
            using var runner = new ZapretRunner(root);
            Directory.CreateDirectory(runner.UserListsDir);
            string include = Path.Combine(runner.UserListsDir,"list-general-user.txt");
            string exclude = Path.Combine(runner.UserListsDir,"list-exclude-user.txt");
            string legacyList = Path.Combine(runner.UserListsDir,"ipset-telegram.txt");
            File.WriteAllText(legacyList,"old");
            File.WriteAllText(Path.Combine(root,"core","strategies.json"),"broken");
            const string original = "rutracker.org\r\n# заметка\n";
            File.WriteAllText(include,original,System.Text.Encoding.UTF8);
            File.WriteAllText(exclude,"other.example");
            runner.EnsureUserLists();
            check(File.ReadAllBytes(include).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(original)), "first domain without BOM");
            check(File.ReadAllText(exclude) == "other.example" && File.ReadAllText(legacyList) == "old", "other files unchanged");
            check(File.Exists(Path.Combine(runner.UserListsDir,"ipset-exclude-user.txt")), "missing list created");
            string relocated=Directory.CreateDirectory(Path.Combine(temp.FullName,"Новая папка")).FullName;
            string prior=Path.Combine(relocated,"previous-install.txt");
            string movedLists=Directory.CreateDirectory(Path.Combine(temp.FullName,"moved","lists")).FullName;
            File.WriteAllText(prior,root+"\r\n",System.Text.Encoding.UTF8);
            File.WriteAllText(Path.Combine(movedLists,"list-exclude-user.txt"),"keep.example");
            using (var moved=new ZapretRunner(relocated,movedLists))
            {
                moved.EnsureUserLists();
                check(File.ReadAllText(Path.Combine(movedLists,"list-general-user.txt"))==original,"migrate after change of installation folder");
                check(File.ReadAllText(Path.Combine(movedLists,"list-exclude-user.txt"))=="keep.example","retain current profile");
                check(!File.Exists(Path.Combine(movedLists,"ipset-telegram.txt")),"ignore managed files from previous path");
            }
            foreach(var invalid in new[]{@"\\server\shared",@"..\other",root+@"\..\other",root+"\r\nsecond"})
            {
                File.WriteAllText(prior,invalid);
                using var bad=new ZapretRunner(relocated,Path.Combine(temp.FullName,"denied"));
                try { bad.EnsureUserLists(); check(false,"invalid migration path accepted"); }
                catch(IOException) { check(!File.Exists(Path.Combine(bad.UserListsDir,".migrated")),"invalid migration path rejected"); }
            }
            string personal=Path.Combine(temp.FullName,"per-user","lists");
            using (var upgraded=new ZapretRunner(root,personal))
            {
                upgraded.EnsureUserLists();
                check(File.ReadAllText(Path.Combine(personal,"list-general-user.txt"))==original,"per-user domains migrated");
                check(!File.Exists(Path.Combine(personal,"ipset-telegram.txt")),"managed list not imported");
                File.Delete(Path.Combine(personal,"list-exclude-user.txt"));
            }
            using (var reopened=new ZapretRunner(root,personal))
            {
                reopened.EnsureUserLists();
                check(File.ReadAllText(Path.Combine(personal,"list-exclude-user.txt"))=="","deleted exclusion not resurrected");
            }
            check(LoginTask.Command(Path.Combine(root,"ZapretUI.exe"))=="\""+Path.Combine(root,"ZapretUI.exe")+"\" --tray","limited startup command");
            var written = File.GetLastWriteTimeUtc(include);
            runner.EnsureUserLists();
            check(File.GetLastWriteTimeUtc(include) == written, "no repeated writes");
            check(runner.CoreDir != Path.Combine(root,"core") && !Directory.Exists(runner.CoreDir), "no fallback to legacy core");
            check(!HealthCheck.Required.Contains("strategies.json"), "obsolete config optional");
            foreach (var item in items)
            {
                var cmd = runner.ResolvePlaceholders(string.Join(" ",item.Args),true,true);
                var rules = cmd.Split(" --new ");
                check(rules.Count(r => r.Contains(include) && (r.Contains("Domain Quic") || r.Contains("Domain TLS"))) == 2 &&
                    cmd.Contains(exclude) && !cmd.Contains(legacyList) && cmd.Contains(Path.Combine(runner.ListsDir,"ipset-telegram.txt")),
                    "isolated managed lists and user TLS/UDP " + item.ShortCode);
            }
            check(!HealthCheck.DomainLists(include,exclude,["notrutracker.org"]).Warning,"domain boundary");
            var clash = HealthCheck.DomainLists(include,exclude,["rutracker.org"]);
            check(clash.Warning && !clash.Detail.Contains("rutracker"),"anonymous VPN overlap");
            File.WriteAllText(include,"forum.rutracker.org");
            File.WriteAllText(exclude,"^rutracker.org");
            check(!HealthCheck.DomainLists(include,exclude).Warning,"exact exclusion only");
            File.WriteAllText(exclude,"rutracker.org");
            check(HealthCheck.DomainLists(include,exclude).Warning,"inherited exclusion");
            check(HealthCheck.DomainLists(include,"",[],exclude).Warning,"built-in exclusion");

            string r = Path.Combine(temp.FullName, "roaming");
            string l = Path.Combine(temp.FullName, "local");
            string clean = Path.Combine(temp.FullName, "fresh");
            UserDataPaths.Migrate(clean, clean);
            string late = Directory.CreateDirectory(Path.Combine(clean, UserDataPaths.PreviousFolder)).FullName;
            File.WriteAllText(Path.Combine(late, "settings.json"), "stale");
            File.WriteAllText(Path.Combine(late, "ai-profiles.dat"), "stale");
            UserDataPaths.Migrate(clean, clean);
            check(!File.Exists(Path.Combine(clean,"1wyler1","settings.json")) &&
                !File.Exists(Path.Combine(clean,"1wyler1","ai-profiles.dat")), "late legacy files ignored");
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
