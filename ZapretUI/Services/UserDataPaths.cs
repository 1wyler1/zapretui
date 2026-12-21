using System.IO;

namespace ZapretUI.Services;

internal static class UserDataPaths
{
    private const string Folder = "1wyler1";
    // Read only the three known files from installations up to 1.0.3.
    internal const string PreviousFolder = "ZeleCompany";
    private const string SettingsName = "settings.json";
    private const string ProfilesName = "ai-profiles.dat";
    private const string RouteName = "ai-route.json";
    private static string Roaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    internal static string Settings => Path.Combine(Roaming, Folder, SettingsName);
    internal static string Profiles => Path.Combine(Local, Folder, ProfilesName);
    internal static string Route => Path.Combine(Local, Folder, RouteName);

    internal static void Migrate() => Migrate(Roaming, Local);

    internal static void Migrate(string roaming, string local)
    {
        if (!Path.IsPathFullyQualified(roaming) || !Path.IsPathFullyQualified(local))
            throw new IOException("Windows AppData is unavailable.");
        MigrateGroup(roaming, "settings", SettingsName);
        MigrateGroup(local, "network", ProfilesName, RouteName);
    }

    private static void MigrateGroup(string root, string group, params string[] names)
    {
        string previous = Path.Combine(root, PreviousFolder);
        string current = Path.Combine(root, Folder);
        string marker = Path.Combine(current, $".zapretui-{group}-v1");
        using var lease = SafeFiles.Guard(marker);
        if (File.Exists(marker)) return;
        // Mark clean installations too. A legacy directory appearing later must not resurrect old data.
        foreach (var dir in new[] { previous, current })
            if (Directory.Exists(dir) && File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Unexpected link in the data directory.");
        Directory.CreateDirectory(current);
        foreach (string name in names)
        {
            string from = Path.Combine(previous, name);
            string to = Path.Combine(current, name);
            if (!File.Exists(from) || File.Exists(to)) continue;
            using var previousLease = SafeFiles.Guard(from);
            if (File.GetAttributes(from).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Unexpected link in the data files.");
            // A PAC recovery record must have only one owner. Keep older settings
            // and encrypted profiles for rollback, never decrypt during migration.
            if (name == RouteName) File.Move(from, to);
            else
            {
                string tmp = to + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.Copy(from, tmp);
                    File.Move(tmp, to);
                }
                finally { File.Delete(tmp); }
            }
        }
        using var done = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }
}
