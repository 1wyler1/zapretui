using System.IO;
namespace ZapretUI.Services;

public abstract class RunnerPaths
{
    public string CoreDir { get; }
    public string UserListsDir { get; }
    public string BinDir { get; }
    public string ListsDir { get; }
    public string LuaDir { get; }
    public string WinwsExePath { get; }

    internal static string RuntimePath(string root) =>
        Path.Combine(root, "core", "v" + typeof(RunnerPaths).Assembly.GetName().Version!.ToString(3));

    internal RunnerPaths(string root, string userLists)
    {
        CoreDir = RuntimePath(root);
        UserListsDir = userLists;
        BinDir = Path.Combine(CoreDir, "bin");
        ListsDir = Path.Combine(CoreDir, "lists");
        LuaDir = Path.Combine(CoreDir, "lua");
        WinwsExePath = Path.Combine(BinDir, "winws2.exe");
    }

    internal string ResolvePlaceholders(string template, bool gameFilterEnabled, bool telegramEnabled)
    {
        // Disabled options must not capture any substitute ports. Drop their entire profiles.
        if (!gameFilterEnabled || !telegramEnabled)
        {
            const string separator = " --new ";
            template = string.Join(separator, template.Split(separator).Where(profile =>
                (gameFilterEnabled || (!profile.Contains("--filter-tcp={GAME_TCP}") &&
                                       !profile.Contains("--filter-udp={GAME_UDP}"))) &&
                (telegramEnabled || !profile.Contains("--filter-udp={TG_UDP}"))));
        }

        return template
            .Replace(",{GAME_TCP}", gameFilterEnabled ? ",1024-65535" : "")
            .Replace(",{GAME_UDP}", gameFilterEnabled ? ",1024-65535" : "")
            .Replace(",{TG_UDP}", telegramEnabled ? ",596-599,1400,3478" : "")
            .Replace("{GAME_TCP}", "1024-65535")
            .Replace("{GAME_UDP}", "1024-65535")
            .Replace("{TG_UDP}", "596-599,1400,3478")
            .Replace("{BIN}", BinDir)
            .Replace("{USER_LISTS}", UserListsDir)
            .Replace("{LISTS}", ListsDir)
            .Replace("{LUA}", LuaDir)
            .Replace("{CORE}", CoreDir);
    }

}
