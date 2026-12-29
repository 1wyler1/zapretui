using System.IO;
using System.Text.Json;

namespace ZapretUI.Services;

public sealed class AppSettings
{
    private string _language = "ru";
    public string Language
    {
        get => _language;
        set => _language = value == "en" ? "en" : "ru";
    }

    private static readonly string SettingsPath = UserDataPaths.Settings;

    // Absent in older settings files: keep YouTube on the browser's native path.
    public bool YouTubeRelayEnabled { get; set; }
    internal bool UseVideoRelay(bool running, bool testing, bool exiting) =>
        YouTubeRelayEnabled && running && !testing && !exiting;

    public bool MinimizeToTray { get; set; } = true;
    public bool BackgroundAlerts { get; set; } = true;
    public bool CheckUpdates { get; set; } = true;
    public bool ShowIntro { get; set; } = true;
    public bool AnimateWaves { get; set; } = true;
    public const string DefaultTheme = "Sunset";
    private string _theme = DefaultTheme;
    public string Theme
    {
        get => _theme;
        set => _theme = value is "Ocean" or "Lavender" or "Emerald" or DefaultTheme ? value : DefaultTheme;
    }

    public bool AiAutoConnect { get; set; }
    public bool VpnFullTunnel { get; set; }
    public string[]? VpnApplications { get; set; }
    public string[]? VpnCustomDomains { get; set; }
    public VpnSiteGroup[]? VpnSiteGroups { get; set; }
    public string[]? AiSelectedSites { get; set; }
    private int _feedRefreshHours;
    public int FeedRefreshHours
    {
        get => _feedRefreshHours;
        set => _feedRefreshHours = value is 1 or 24 ? value : 0;
    }

    public bool AiNoticeAccepted { get; set; }
    public AdaptivePlan? Adaptive { get; set; }
    public string? LastStrategyName { get; set; }
    public bool GameFilterEnabled { get; set; } = true;
    public bool TelegramBypassEnabled { get; set; } = true;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = System.Text.Encoding.UTF8.GetString(SafeFiles.Read(SettingsPath,1024*1024)).TrimStart('\uFEFF');
                var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                VpnGroups.Migrate(settings);
                return settings;
            }
        }
        catch { }

        return new AppSettings();
    }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public bool Save()
    {
        try
        {
            using var lease = SafeFiles.Guard(SettingsPath);
            var temp = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                SafeFiles.Create(temp, JsonSerializer.SerializeToUtf8Bytes(this, Options));
                File.Move(temp, SettingsPath, true);
                return true;
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
