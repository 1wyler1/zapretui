using System.Windows.Controls;
using System.Windows.Media;

namespace ZapretUI;

public partial class MainWindow
{
    private sealed record Palette(string Name, Color Accent, Color Deep, Color Wave, Color Glow, Color Base);

    private static Color Rgb(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static readonly Dictionary<string, Palette> Themes = new()
    {
        ["Sunset"]  = new(UiText.Get("Закат"),   Rgb(0xFF9779), Rgb(0x813D37), Rgb(0xEF507A), Rgb(0x422129), Rgb(0x180F13)),
        ["Emerald"] = new(UiText.Get("Изумруд"), Rgb(0x34D399), Rgb(0x165748), Rgb(0x0E96A3), Rgb(0x112829), Rgb(0x080D11)),
        ["Ocean"]   = new(UiText.Get("Океан"),   Rgb(0x55C6FF), Rgb(0x154F76), Rgb(0x536DF5), Rgb(0x112C45), Rgb(0x070D19)),
        ["Lavender"] = new(UiText.Get("Лаванда"), Rgb(0xBC9BFF), Rgb(0x523C80), Rgb(0xD463D3), Rgb(0x302044), Rgb(0x100C1B)),
    };

    // These brushes are also used by controls updated from code (including live test results).
    private readonly SolidColorBrush Accent = new();
    private readonly SolidColorBrush ConnectedFill = new();
    private string? _currentTheme;

    private static Color Blend(Color from, Color to, double amount) =>
        Color.FromRgb((byte)(from.R + (to.R - from.R) * amount),
                      (byte)(from.G + (to.G - from.G) * amount),
                      (byte)(from.B + (to.B - from.B) * amount));

    private void CreateThemeChoices()
    {
        foreach (var (id, palette) in Themes)
        {
            var choice = new RadioButton
            {
                Tag = id, Content = palette.Name,
                Foreground = new SolidColorBrush(palette.Accent),
                Background = new SolidColorBrush(palette.Glow),
                BorderBrush = new SolidColorBrush(palette.Wave),
                Style = (System.Windows.Style)ThemeOptions.FindResource("ThemeChoice")
            };
            choice.Click += Preference_Click;
            ThemeOptions.Children.Add(choice);
        }
    }

    private void ApplyTheme(string id)
    {
        foreach (RadioButton choice in ThemeOptions.Children)
            choice.IsChecked = (string)choice.Tag == id;
        if (_currentTheme == id) return;
        _currentTheme = id;
        var p = Themes[id];
        var light = Blend(p.Accent, Colors.White, .23);
        var panel = Blend(p.Base, Rgb(0x738999), .09);
        var selected = Blend(p.Glow, p.Accent, .075);
        var line = Blend(panel, p.Accent, .24);
        Accent.Color = p.Accent;
        ConnectedFill.Color = p.Deep;
        void Brush(string name, Color color) => Resources[name] = new SolidColorBrush(color);
        void Stop(string name, Color color, byte alpha = 255) =>
            Resources[name] = Color.FromArgb(alpha, color.R, color.G, color.B);

        Brush("ThemeAccent", p.Accent);
        Resources["BrandMark"] = new LinearGradientBrush(p.Accent, p.Wave, 90);
        Brush("ThemeHighlight", light);
        Brush("ThemeNote", Blend(p.Accent, Colors.White, .64));
        Brush("ThemeTint", selected);
        Brush("ThemeLine", line);
        Brush("ThemeFocus", Blend(p.Deep, p.Accent, .52));
        Brush("ThemeDeep", p.Deep);
        Brush("ThemeBase", p.Base);
        Brush("ThemeSidebar", Blend(p.Base, panel, .62));
        Brush("ThemePanel", panel);
        Brush("ThemeRaised", Blend(panel, Rgb(0x8795AC), .075));
        Brush("ThemeEdge", Blend(panel, Rgb(0xA1B3C5), .16));
        Stop("GlowColor", p.Glow);
        Stop("MidColor", Blend(p.Base, p.Glow, .27));
        Stop("BaseColor", p.Base);
        Stop("GlassTop", Blend(panel, p.Glow, .45), 225);
        Stop("GlassBottom", panel, 205);
        Stop("AiFadeStart", p.Glow, 0);
        Stop("AiFadeEnd", panel, 0);
        Stop("PanelColor", panel);
        Stop("AccentColor", p.Accent);
        Stop("HighlightColor", light);
        Stop("TintColor", selected);
        Stop("LineColor", line);
        Stop("AccentFade", p.Accent, 0);
        Stop("AccentSheen", light, 57);
        Stop("IntroGlow", p.Accent, 24);

        foreach (var wave in new[] { SignalWave, PanelWave, AiWave })
            wave.SetColors(p.Wave, p.Accent, Blend(p.Accent, Colors.White, .54));
    }
}
