using System;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Kala.Services;

internal static class ColorUtil
{
    /// <summary>Mengambil warna aksen yang hidup dari album art (dipakai untuk progress bar & equalizer).</summary>
    public static Color AccentFrom(BitmapSource src)
    {
        try
        {
            var small = new TransformedBitmap(src, new ScaleTransform(24.0 / src.PixelWidth, 24.0 / src.PixelHeight));
            var conv = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            var px = new byte[w * h * 4];
            conv.CopyPixels(px, w * 4, 0);

            double r = 0, g = 0, b = 0, total = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                double bb = px[i], gg = px[i + 1], rr = px[i + 2];
                double max = Math.Max(rr, Math.Max(gg, bb)), min = Math.Min(rr, Math.Min(gg, bb));
                double sat = max <= 0 ? 0 : (max - min) / max;
                double lum = max / 255.0;
                double weight = sat * sat * (lum > 0.2 ? 1 : 0.1) + 0.005;
                r += rr * weight; g += gg * weight; b += bb * weight; total += weight;
            }

            var (hue, s, l) = ToHsl(r / total, g / total, b / total);
            s = Math.Max(s, 0.55);
            l = Math.Clamp(l, 0.58, 0.70);
            return FromHsl(hue, s, l);
        }
        catch
        {
            return MediaService.DefaultAccent;
        }
    }

    /// <summary>
    /// Mendeteksi apakah thumbnail dari SMTC hanya berupa ikon aplikasi / logo placeholder Spotify
    /// (memiliki sudut transparan atau hanya berisi lingkaran hijau Spotify di atas latar hitam pekat).
    /// </summary>
    public static bool IsLikelyAppLogoPlaceholder(BitmapSource src)
    {
        try
        {
            var small = new TransformedBitmap(src, new ScaleTransform(24.0 / src.PixelWidth, 24.0 / src.PixelHeight));
            var conv = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            if (w < 8 || h < 8) return true;

            var px = new byte[w * h * 4];
            conv.CopyPixels(px, w * 4, 0);

            int PixelOffset(int x, int y) => (y * w + x) * 4;

            // 1. Cek transparansi di 4 sudut (ikon aplikasi PNG selalu punya sudut transparan, sedangkan album cover selalu opaque)
            int[] corners =
            {
                PixelOffset(0, 0),
                PixelOffset(w - 1, 0),
                PixelOffset(0, h - 1),
                PixelOffset(w - 1, h - 1)
            };
            int transparentCorners = 0;
            foreach (int c in corners)
            {
                if (px[c + 3] < 210) transparentCorners++;
            }
            if (transparentCorners >= 2) return true;

            int totalPixels = w * h;
            int transparentCount = 0;
            int darkCount = 0;
            int spotifyGreenCount = 0;
            int otherColorCount = 0;

            for (int i = 0; i < px.Length; i += 4)
            {
                byte b = px[i], g = px[i + 1], r = px[i + 2], a = px[i + 3];
                if (a < 200)
                {
                    transparentCount++;
                    continue;
                }
                if (r < 45 && g < 48 && b < 45)
                {
                    darkCount++;
                }
                else if (g > 110 && g > r * 1.5 && g > b * 1.35 && r < 100)
                {
                    spotifyGreenCount++;
                }
                else if (g >= r && r < 75 && b < 75 && g < 125)
                {
                    // Anti-aliasing tepi hijau ke hitam
                    darkCount++;
                }
                else
                {
                    otherColorCount++;
                }
            }

            if (transparentCount > totalPixels / 10) return true;

            // 2. Cek pola khas logo Spotify di atas kotak hitam: 4 sudut gelap pekat + lingkaran tengah hijau Spotify tanpa warna lain
            bool cornersDark = true;
            foreach (int c in corners)
            {
                if (px[c] >= 42 || px[c + 1] >= 42 || px[c + 2] >= 42)
                {
                    cornersDark = false;
                    break;
                }
            }

            if (cornersDark &&
                spotifyGreenCount >= totalPixels * 0.14 &&
                darkCount >= totalPixels * 0.20 &&
                otherColorCount <= 6)
            {
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static (double h, double s, double l) ToHsl(double r, double g, double b)
    {
        r /= 255; g /= 255; b /= 255;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double h = 0, s, l = (max + min) / 2;
        double d = max - min;
        if (d < 1e-6) return (0, 0, l);
        s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
        else if (max == g) h = (b - r) / d + 2;
        else h = (r - g) / d + 4;
        return (h / 6, s, l);
    }

    private static Color FromHsl(double h, double s, double l)
    {
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        byte C(double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            double v = t < 1.0 / 6 ? p + (q - p) * 6 * t
                     : t < 0.5 ? q
                     : t < 2.0 / 3 ? p + (q - p) * (2.0 / 3 - t) * 6
                     : p;
            return (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
        }
        return Color.FromRgb(C(h + 1.0 / 3), C(h), C(h - 1.0 / 3));
    }
}
