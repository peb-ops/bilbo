using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace Bilbo.Services;

/// <summary>
/// Applies one of Bilbo's themes: the Fluent light/dark mode plus Bilbo's own palette (BilboXxx brush resources),
/// including a soft accent of its own. Mode is a theme name, or "System" (Light or Dark, following Windows).
/// Light and Dark use the colors of VS Code's default themes (Light Modern / Dark Modern), familiar to developers.
/// </summary>
public static class ThemeService
{
    sealed record Theme(string Name, bool Dark, Dictionary<string, string> Colors);

    /// <summary>Theme names and menu labels, in menu order.</summary>
    public static readonly (string Mode, string Label)[] Choices =
    [
        ("System", "Follow Windows (Light / Dark)"),
        ("Light", "Light"),
        ("Dark", "Dark"),
        ("Linen", "Linen: soft light"),
        ("Evergreen", "Evergreen: soft dark"),
        ("Harbor", "Harbor: cool"),
        ("Sandstone", "Sandstone: warm"),
        ("Lavender", "Lavender: dim"),
    ];

    public static string Mode { get; private set; } = "System";
    public static bool IsDark { get; private set; }
    public static event Action? Changed;

    static bool hooked;

    // Accent: lines, meters, check marks. AccentTint + AccentInk: soft fill with dark (or light) text for the main
    // button. DangerSoft + DangerInk: Delete when it can act. Good + GoodSoft: added lines and new files in the Git pane. Soft and washed on purpose: nothing glares.
    static readonly Theme[] Themes =
    [
        new("Light", false, new()
        {
            ["BilboBg"] = "#F8F8F8", ["BilboChrome"] = "#F8F8F8", ["BilboChrome2"] = "#F3F3F3",
            ["BilboPanel"] = "#FFFFFF", ["BilboRaised"] = "#FFFFFF", ["BilboField"] = "#FFFFFF",
            ["BilboSunken"] = "#F2F2F2", ["BilboSegmentOn"] = "#FFFFFF",
            ["BilboStroke"] = "#E5E5E5", ["BilboStrokeSoft"] = "#EDEDED",
            ["BilboText"] = "#3B3B3B", ["BilboText2"] = "#4A4A4A", ["BilboMuted"] = "#6E6E6E",
            ["BilboTrack"] = "#E5E5E5", ["BilboKbd"] = "#EBEBEB", ["BilboIdleCursor"] = "#F0F0F0",
            ["BilboHover"] = "#F0F0F0", ["BilboPressed"] = "#E4E4E4", ["BilboDanger"] = "#C72E2E", ["BilboWarn"] = "#8A5A00",
            ["BilboAccent"] = "#005FB8", ["BilboAccentTint"] = "#DCEBF8", ["BilboAccentInk"] = "#004A8F", ["BilboOnAccent"] = "#FFFFFF",
            ["BilboGood"] = "#1A7F37", ["BilboGoodSoft"] = "#DFF2E3",
            ["BilboDangerSoft"] = "#F9E3E3", ["BilboDangerInk"] = "#A1260D",
        }),
        new("Dark", true, new()
        {
            ["BilboBg"] = "#181818", ["BilboChrome"] = "#181818", ["BilboChrome2"] = "#1C1C1C",
            ["BilboPanel"] = "#1F1F1F", ["BilboRaised"] = "#252526", ["BilboField"] = "#313131",
            ["BilboSunken"] = "#1A1A1A", ["BilboSegmentOn"] = "#37373D",
            ["BilboStroke"] = "#2B2B2B", ["BilboStrokeSoft"] = "#262626",
            ["BilboText"] = "#CCCCCC", ["BilboText2"] = "#BDBDBD", ["BilboMuted"] = "#9D9D9D",
            ["BilboTrack"] = "#3C3C3C", ["BilboKbd"] = "#313131", ["BilboIdleCursor"] = "#2A2D2E",
            ["BilboHover"] = "#2A2D2E", ["BilboPressed"] = "#37373D", ["BilboDanger"] = "#F48771", ["BilboWarn"] = "#CCA700",
            ["BilboAccent"] = "#0078D4", ["BilboAccentTint"] = "#04395E", ["BilboAccentInk"] = "#FFFFFF", ["BilboOnAccent"] = "#FFFFFF",
            ["BilboGood"] = "#73C991", ["BilboGoodSoft"] = "#1E3326",
            ["BilboDangerSoft"] = "#4B1F1F", ["BilboDangerInk"] = "#F8B4A6",
        }),
        new("Linen", false, new()
        {
            ["BilboBg"] = "#F4F2EC", ["BilboChrome"] = "#EFECE4", ["BilboChrome2"] = "#F2EFE8",
            ["BilboPanel"] = "#FBFAF7", ["BilboRaised"] = "#FDFCFA", ["BilboField"] = "#FDFCFA",
            ["BilboSunken"] = "#EAE7DF", ["BilboSegmentOn"] = "#FDFCFA",
            ["BilboStroke"] = "#DDD8CC", ["BilboStrokeSoft"] = "#EAE6DD",
            ["BilboText"] = "#2B2A26", ["BilboText2"] = "#45433D", ["BilboMuted"] = "#68645B",
            ["BilboTrack"] = "#E3DFD5", ["BilboKbd"] = "#E4E0D6", ["BilboIdleCursor"] = "#EDE9E0",
            ["BilboHover"] = "#ECE8DF", ["BilboPressed"] = "#E3DFD5", ["BilboDanger"] = "#A63D30", ["BilboWarn"] = "#80540A",
            ["BilboAccent"] = "#7F9C88", ["BilboAccentTint"] = "#DCE6DB", ["BilboAccentInk"] = "#2F4A39", ["BilboOnAccent"] = "#FFFFFF",
            ["BilboGood"] = "#3F7A4A", ["BilboGoodSoft"] = "#E1ECDC",
            ["BilboDangerSoft"] = "#F2E0DC", ["BilboDangerInk"] = "#7A3328",
        }),
        new("Evergreen", true, new()
        {
            ["BilboBg"] = "#191C1A", ["BilboChrome"] = "#1E2220", ["BilboChrome2"] = "#202422",
            ["BilboPanel"] = "#212522", ["BilboRaised"] = "#272C29", ["BilboField"] = "#1C201E",
            ["BilboSunken"] = "#1C201E", ["BilboSegmentOn"] = "#313733",
            ["BilboStroke"] = "#353B37", ["BilboStrokeSoft"] = "#2A2F2B",
            ["BilboText"] = "#E4E7E2", ["BilboText2"] = "#C5CBC6", ["BilboMuted"] = "#9BA39D",
            ["BilboTrack"] = "#353B37", ["BilboKbd"] = "#313733", ["BilboIdleCursor"] = "#2C322E",
            ["BilboHover"] = "#2A302C", ["BilboPressed"] = "#333A35", ["BilboDanger"] = "#F0A397", ["BilboWarn"] = "#E8C27A",
            ["BilboAccent"] = "#7FA88B", ["BilboAccentTint"] = "#2C3B31", ["BilboAccentInk"] = "#CDE3D2", ["BilboOnAccent"] = "#191C1A",
            ["BilboGood"] = "#9ED4A8", ["BilboGoodSoft"] = "#24392B",
            ["BilboDangerSoft"] = "#3D2A28", ["BilboDangerInk"] = "#F0C2B8",
        }),
        new("Harbor", false, new()
        {
            ["BilboBg"] = "#EEF1F4", ["BilboChrome"] = "#E8ECF0", ["BilboChrome2"] = "#EBEEF2",
            ["BilboPanel"] = "#FAFBFC", ["BilboRaised"] = "#FFFFFF", ["BilboField"] = "#FFFFFF",
            ["BilboSunken"] = "#E4E8ED", ["BilboSegmentOn"] = "#FFFFFF",
            ["BilboStroke"] = "#D6DCE3", ["BilboStrokeSoft"] = "#E4E8ED",
            ["BilboText"] = "#232830", ["BilboText2"] = "#3D434D", ["BilboMuted"] = "#5C6370",
            ["BilboTrack"] = "#DCE1E7", ["BilboKbd"] = "#DFE4EA", ["BilboIdleCursor"] = "#E8ECF0",
            ["BilboHover"] = "#E9EDF1", ["BilboPressed"] = "#DFE4EA", ["BilboDanger"] = "#A33A3A", ["BilboWarn"] = "#7D5500",
            ["BilboAccent"] = "#7189AD", ["BilboAccentTint"] = "#DAE2EE", ["BilboAccentInk"] = "#273A55", ["BilboOnAccent"] = "#FFFFFF",
            ["BilboGood"] = "#2F7046", ["BilboGoodSoft"] = "#DDEDE2",
            ["BilboDangerSoft"] = "#F2E1E1", ["BilboDangerInk"] = "#7A2E2E",
        }),
        new("Sandstone", false, new()
        {
            ["BilboBg"] = "#F5EFE8", ["BilboChrome"] = "#EFE7DD", ["BilboChrome2"] = "#F2EBE2",
            ["BilboPanel"] = "#FCF9F5", ["BilboRaised"] = "#FFFDFA", ["BilboField"] = "#FFFDFA",
            ["BilboSunken"] = "#EBE2D7", ["BilboSegmentOn"] = "#FFFDFA",
            ["BilboStroke"] = "#E0D5C7", ["BilboStrokeSoft"] = "#ECE3D8",
            ["BilboText"] = "#2D2925", ["BilboText2"] = "#4A443D", ["BilboMuted"] = "#695F55",
            ["BilboTrack"] = "#E6DCD0", ["BilboKbd"] = "#E8DED2", ["BilboIdleCursor"] = "#EFE7DD",
            ["BilboHover"] = "#F0E8DE", ["BilboPressed"] = "#E6DCD0", ["BilboDanger"] = "#A1352F", ["BilboWarn"] = "#7F530A",
            ["BilboAccent"] = "#B98770", ["BilboAccentTint"] = "#F0DED2", ["BilboAccentInk"] = "#6B3B26", ["BilboOnAccent"] = "#FFFFFF",
            ["BilboGood"] = "#4F7A3E", ["BilboGoodSoft"] = "#E5ECD9",
            ["BilboDangerSoft"] = "#F1DCDA", ["BilboDangerInk"] = "#7A2B28",
        }),
        new("Lavender", true, new()
        {
            ["BilboBg"] = "#2A2833", ["BilboChrome"] = "#2F2D38", ["BilboChrome2"] = "#312F3A",
            ["BilboPanel"] = "#33313D", ["BilboRaised"] = "#3A3845", ["BilboField"] = "#2C2A35",
            ["BilboSunken"] = "#2C2A35", ["BilboSegmentOn"] = "#45424F",
            ["BilboStroke"] = "#4A4755", ["BilboStrokeSoft"] = "#3C3946",
            ["BilboText"] = "#E8E6EE", ["BilboText2"] = "#CBC8D4", ["BilboMuted"] = "#ABA7B8",
            ["BilboTrack"] = "#4A4755", ["BilboKbd"] = "#45424F", ["BilboIdleCursor"] = "#3C3946",
            ["BilboHover"] = "#3C3A47", ["BilboPressed"] = "#45424F", ["BilboDanger"] = "#F2A4AE", ["BilboWarn"] = "#E8C77F",
            ["BilboAccent"] = "#A397CC", ["BilboAccentTint"] = "#443F58", ["BilboAccentInk"] = "#DCD5F2", ["BilboOnAccent"] = "#2A2833",
            ["BilboGood"] = "#9ED9B0", ["BilboGoodSoft"] = "#2E4038",
            ["BilboDangerSoft"] = "#4A3036", ["BilboDangerInk"] = "#F2C4CB",
        }),
    ];

    /// <summary>The theme a mode stands for ("System": Light or Dark, following Windows).</summary>
    public static string Resolve(string? mode, bool systemDark) =>
        Themes.Any(t => t.Name == mode) ? mode! : systemDark ? "Dark" : "Light";

    public static void Apply(string? mode)
    {
        Mode = Themes.Any(t => t.Name == mode) ? mode! : "System";
        var theme = Themes.First(t => t.Name == Resolve(Mode, SystemPrefersDark()));
        IsDark = theme.Dark;

        var app = Application.Current;
        var wanted = IsDark ? ThemeMode.Dark : ThemeMode.Light;
        if (!app.ThemeMode.Equals(wanted)) app.ThemeMode = wanted;

        foreach (var (key, hex) in theme.Colors)
            app.Resources[key] = MakeBrush(Parse(hex));

        // Derived from the theme's accent: selected rows, drop targets, the active panel's outline.
        var accent = Parse(theme.Colors["BilboAccent"]);
        app.Resources["BilboAccentSoft"] = MakeBrush(accent, IsDark ? 0.26 : 0.22);
        app.Resources["BilboAccentFaint"] = MakeBrush(accent, IsDark ? 0.14 : 0.11);
        app.Resources["BilboAccentBorder"] = MakeBrush(accent, 0.8);
        app.Resources["BilboOnAccentKbd"] = MakeBrush(Parse(theme.Colors["BilboRaised"]));

        // Button mouseovers take the accent's own hue (analogous, so they belong to the theme) mixed into the panel
        // color, strong enough to see at a glance. Copy deepens its tint; Delete deepens its red, which sits across the
        // color wheel from the cool accents, so the destructive action never looks like the others.
        var panel = Parse(theme.Colors["BilboPanel"]);
        app.Resources["BilboButtonHover"] = MakeBrush(Blend(panel, accent, IsDark ? 0.30 : 0.32));
        app.Resources["BilboButtonPressed"] = MakeBrush(Blend(panel, accent, IsDark ? 0.42 : 0.46));
        app.Resources["BilboAccentTintHover"] = MakeBrush(Blend(Parse(theme.Colors["BilboAccentTint"]), accent, IsDark ? 0.40 : 0.45));
        app.Resources["BilboDangerHover"] = MakeBrush(Blend(Parse(theme.Colors["BilboDangerSoft"]), Parse(theme.Colors["BilboDanger"]), IsDark ? 0.30 : 0.38));
        // Light themes: the hover fills above are strong enough to see, so their text deepens too to stay readable
        // (4.5:1 or better in every light theme).
        var black = Color.FromRgb(0, 0, 0);
        app.Resources["BilboAccentInkHover"] = MakeBrush(IsDark ? Parse(theme.Colors["BilboAccentInk"]) : Blend(Parse(theme.Colors["BilboAccentInk"]), black, 0.45));
        app.Resources["BilboDangerInkHover"] = MakeBrush(IsDark ? Parse(theme.Colors["BilboDangerInk"]) : Blend(Parse(theme.Colors["BilboDangerInk"]), black, 0.45));

        if (!hooked)
        {
            hooked = true;
            // "Follow Windows" switches when Windows switches light/dark.
            SystemEvents.UserPreferenceChanged += (_, _) => app.Dispatcher.BeginInvoke(() => { if (Mode == "System") Apply(Mode); });
        }
        Changed?.Invoke();
    }

    static Color Blend(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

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
}
