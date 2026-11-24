using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace Bilbo.Services;

/// <summary>
/// Applies the Fluent theme mode plus Bilbo's own palette (BilboXxx brush resources) and the Windows accent color.
/// Mode: "System" (follows Windows), "Light" or "Dark".
/// </summary>
public static class ThemeService
{
    public static string Mode { get; private set; } = "System";
    public static bool IsDark { get; private set; }
    public static event Action? Changed;

    static bool hooked;

    static readonly Dictionary<string, string> Dark = new()
    {
        ["BilboBg"] = "#1B1B1B", ["BilboChrome"] = "#202020", ["BilboChrome2"] = "#222222",
        ["BilboPanel"] = "#272727", ["BilboRaised"] = "#2D2D2D", ["BilboField"] = "#1E1E1E",
        ["BilboSunken"] = "#1E1E1E", ["BilboSegmentOn"] = "#3A3A3A",
        ["BilboStroke"] = "#3A3A3A", ["BilboStrokeSoft"] = "#313131",
        ["BilboText"] = "#F3F3F3", ["BilboText2"] = "#CFCFCF", ["BilboMuted"] = "#A8A8A8",
        ["BilboTrack"] = "#3A3A3A", ["BilboKbd"] = "#3B3B3B", ["BilboIdleCursor"] = "#363636",
        ["BilboHover"] = "#303030", ["BilboPressed"] = "#383838", ["BilboDanger"] = "#FF8A80", ["BilboWarn"] = "#FFC46B",
    };

    static readonly Dictionary<string, string> Light = new()
    {
        ["BilboBg"] = "#EBEBEB", ["BilboChrome"] = "#F6F6F6", ["BilboChrome2"] = "#F2F2F2",
        ["BilboPanel"] = "#FFFFFF", ["BilboRaised"] = "#FFFFFF", ["BilboField"] = "#FFFFFF",
        ["BilboSunken"] = "#EDEDED", ["BilboSegmentOn"] = "#FFFFFF",
        ["BilboStroke"] = "#D6D6D6", ["BilboStrokeSoft"] = "#ECECEC",
        ["BilboText"] = "#1A1A1A", ["BilboText2"] = "#3B3B3B", ["BilboMuted"] = "#5E5E5E",
        ["BilboTrack"] = "#E0E0E0", ["BilboKbd"] = "#ECECEC", ["BilboIdleCursor"] = "#E9E9E9",
        ["BilboHover"] = "#F0F0F0", ["BilboPressed"] = "#E6E6E6", ["BilboDanger"] = "#C62828", ["BilboWarn"] = "#8A5200",
    };

    public static void Apply(string? mode)
    {
        Mode = mode is "Light" or "Dark" ? mode : "System";
        var app = Application.Current;

        var wanted = Mode switch { "Light" => ThemeMode.Light, "Dark" => ThemeMode.Dark, _ => ThemeMode.System };
        if (!app.ThemeMode.Equals(wanted)) app.ThemeMode = wanted;

        IsDark = Mode == "Dark" || (Mode == "System" && SystemPrefersDark());
        foreach (var (key, hex) in IsDark ? Dark : Light)
            app.Resources[key] = MakeBrush((Color)ColorConverter.ConvertFromString(hex));

        // The same accent shades Windows uses for text/fills on dark vs. light surfaces.
        var accent = IsDark ? SystemColors.AccentColorLight2 : SystemColors.AccentColorDark1;
        app.Resources["BilboAccent"] = MakeBrush(accent);
        app.Resources["BilboAccentSoft"] = MakeBrush(accent, IsDark ? 0.24 : 0.18);
        app.Resources["BilboAccentFaint"] = MakeBrush(accent, IsDark ? 0.12 : 0.09);
        app.Resources["BilboAccentBorder"] = MakeBrush(accent, 0.75);

        bool darkText = Luminance(accent) > 0.4;
        app.Resources["BilboOnAccent"] = MakeBrush(darkText ? Color.FromRgb(0x14, 0x14, 0x14) : Colors.White);
        app.Resources["BilboOnAccentKbd"] = MakeBrush(darkText ? Color.FromArgb(36, 0, 0, 0) : Color.FromArgb(56, 255, 255, 255));

        if (!hooked)
        {
            hooked = true;
            // Follow Windows when it switches light/dark or changes the accent color.
            SystemEvents.UserPreferenceChanged += (_, _) => app.Dispatcher.BeginInvoke(() => Apply(Mode));
        }
        Changed?.Invoke();
    }

    static bool SystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    static SolidColorBrush MakeBrush(Color c, double alpha = 1)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(alpha * c.A), c.R, c.G, c.B));
        brush.Freeze();
        return brush;
    }

    static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }
}
