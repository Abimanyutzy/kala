using System;
using System.Windows;
using System.Windows.Media;

namespace Kala;

public sealed record ThemePresetInfo(
    string Key,
    string Name,
    string BaseDarkHex,
    string MidHex,
    string AccentHex,
    string SoftHex);

/// <summary>
/// Sistem warna Kala. Permukaan notch tetap hitam pekat (menyatu dengan bezel layar);
/// warna tema hanya dipakai sebagai aksen kecil: progress, toggle, indikator.
/// </summary>
internal static class Theme
{
    public static readonly ThemePresetInfo[] Presets =
    {
        new("KalaBlue",   "Biru Kala",    "#02347A", "#1F5FD1", "#5B9BFF", "#A9C8FF"),
        new("Cosmic",     "Ungu Kosmik",  "#2A1260", "#6B46E0", "#9F86FF", "#CFC2FF"),
        new("Emerald",    "Hijau Zamrud", "#053D30", "#12976E", "#3FD3A0", "#A6EBD3"),
        new("Sakura",     "Merah Sakura", "#4F0E26", "#C93B66", "#FF7096", "#FFB8CA"),
        new("Sunset",     "Emas Senja",   "#4A2606", "#C77A16", "#FFB44D", "#FFDCA6"),
        new("Monochrome", "Monokrom",     "#15171C", "#5A6170", "#C3C9D4", "#E6E9EE"),
    };

    public static Color Blue { get; private set; } = Hex("#02347A");
    public static Color BlueMid { get; private set; } = Hex("#1F5FD1");
    public static Color AccentColor { get; private set; } = Hex("#5B9BFF");
    public static Color AccentSoftColor { get; private set; } = Hex("#A9C8FF");

    // Tipografi: 3 tingkat kontras saja.
    public static readonly SolidColorBrush Ink = Solid("#F2F4F8");
    public static readonly SolidColorBrush Mist = Solid("#9BA3B4");
    public static readonly SolidColorBrush Faint = Solid("#646C7C");
    public static readonly SolidColorBrush OnLight = Solid("#0B0C10");

    public static SolidColorBrush Accent { get; private set; } = Solid("#5B9BFF");
    public static SolidColorBrush AccentSoft { get; private set; } = Solid("#A9C8FF");
    public static SolidColorBrush AccentTint { get; private set; } = Solid("#295B9BFF");

    public static readonly SolidColorBrush Green = Solid("#34D399");
    public static readonly SolidColorBrush Red = Solid("#FF6961");
    public static readonly SolidColorBrush Amber = Solid("#FFB547");
    public static readonly SolidColorBrush DueBg = Solid("#1FFF6961");
    public static readonly SolidColorBrush DueBorder = Solid("#40FF6961");
    public static readonly SolidColorBrush SoonBg = Solid("#1AFFB547");
    public static readonly SolidColorBrush SoonBorder = Solid("#40FFB547");

    // Permukaan
    public static readonly SolidColorBrush Track = Solid("#1FFFFFFF");
    public static readonly SolidColorBrush CardBg = Solid("#0DFFFFFF");
    public static readonly SolidColorBrush CardHover = Solid("#17FFFFFF");
    public static readonly SolidColorBrush Line = Solid("#14FFFFFF");
    public static readonly SolidColorBrush Selected = Solid("#1FFFFFFF");

    public static LinearGradientBrush AccentGradient { get; private set; } = BuildAccentGradient();
    public static LinearGradientBrush NotchSolid { get; private set; } = BuildNotchSolid(Hex("#02347A"));
    public static LinearGradientBrush NotchGlassTint { get; private set; } = BuildNotchGlassTint(Hex("#02347A"));

    public static ThemePresetInfo GetPreset(string? key)
    {
        foreach (var p in Presets)
            if (string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)) return p;
        return Presets[0];
    }

    public static void ApplyPreset(string? key)
    {
        var p = GetPreset(key);
        Blue = Hex(p.BaseDarkHex);
        BlueMid = Hex(p.MidHex);
        AccentColor = Hex(p.AccentHex);
        AccentSoftColor = Hex(p.SoftHex);

        Accent = Solid(AccentColor);
        AccentSoft = Solid(AccentSoftColor);
        AccentTint = Solid(Color.FromArgb(0x29, AccentColor.R, AccentColor.G, AccentColor.B));
        AccentGradient = BuildAccentGradient();
        NotchSolid = BuildNotchSolid(Blue);
        NotchGlassTint = BuildNotchGlassTint(Blue);
    }

    public static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    private static LinearGradientBrush BuildAccentGradient() =>
        Freeze(new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Scale(AccentColor, 0.82), 0),
                new GradientStop(AccentColor, 1),
            }, new Point(0, 0.5), new Point(1, 0.5)));

    /// <summary>Hitam pekat di atas, hanya sedikit rona tema di bagian paling bawah.</summary>
    private static LinearGradientBrush BuildNotchSolid(Color baseDark) =>
        Freeze(new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Colors.Black, 0.00),
                new GradientStop(Colors.Black, 0.55),
                new GradientStop(Scale(baseDark, 0.38), 1.00),
            }, new Point(0, 0), new Point(0, 1)));

    /// <summary>
    /// Efek kaca ala Apple (macOS/iOS Vibrancy): jauh lebih bening &amp; transparan (~32-42% tint)
    /// dengan pantulan frost tipis agar warna di belakang notch tembus jelas namun teks tetap tajam.
    /// </summary>
    private static LinearGradientBrush BuildNotchGlassTint(Color baseDark) =>
        Freeze(new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Hex("#4A0A0D14"), 0.00),
                new GradientStop(Hex("#3E0A0D14"), 0.50),
                new GradientStop(WithAlpha(Scale(baseDark, 0.75), 0x52), 1.00),
            }, new Point(0, 0), new Point(0, 1)));

    private static Color Scale(Color c, double f) =>
        Color.FromRgb((byte)(c.R * f), (byte)(c.G * f), (byte)(c.B * f));

    public static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static SolidColorBrush Solid(string hex) => Solid(Hex(hex));

    private static SolidColorBrush Solid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static T Freeze<T>(T b) where T : Freezable
    {
        b.Freeze();
        return b;
    }
}
