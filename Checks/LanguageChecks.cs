using System.Text;
using System.Text.Json;
using ZapretUI.Services;

internal static class LanguageChecks
{
    public static void Run(Action<bool, string> check)
    {
        check(JsonSerializer.Deserialize<AppSettings>("{}")!.Language == "ru", "Legacy language");
        var settings = new AppSettings { Language = "xx" };
        check(settings.Language == "ru", "Unknown language");
        settings.Language = "en";
        check(JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!.Language == "en", "Save language");
        try
        {
            UiText.SetLanguage("en");
            check(UiText.Get("Настройки") == "Settings" && UiText.Get("custom") == "custom", "English and fallback");
            check(UiText.Format($"Весь трафик  ·  {TimeSpan.FromSeconds(75):mm\\:ss}") == "All traffic  ·  01:15", "English duration");
            check(UiText.Format($"{12} мс") == "12 ms", "English latency");
            foreach (var (source, translation) in UiText.Catalog.English)
            {
                check(!string.IsNullOrWhiteSpace(translation) &&
                      CompositeFormat.Parse(source).MinimumArgumentCount == CompositeFormat.Parse(translation).MinimumArgumentCount,
                      "Translation format " + source);
            }
        }
        finally { UiText.SetLanguage("ru"); }
        check(UiText.Get("Настройки") == "Настройки", "Russian restored");
    }
}
