using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Kala.Services;

/// <summary>
/// Menyediakan informasi baterai, kalkulasi fase bulan astronomis, dan waktu sholat offline
/// untuk halaman Widgets dan Status Ring.
/// </summary>
public static class SystemInfoService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps);

    public static (int Percent, bool IsCharging) GetBatteryInfo()
    {
        if (GetSystemPowerStatus(out var sps))
        {
            int pct = sps.BatteryLifePercent <= 100 ? sps.BatteryLifePercent : 100;
            bool charging = sps.ACLineStatus == 1 || (sps.BatteryFlag & 8) != 0;
            return (pct, charging);
        }
        return (100, false);
    }

    /// <summary>Menghitung fase bulan saat ini secara offline. Fraction: 0 = bulan baru, 0.5 = purnama.</summary>
    public static (string Name, double Fraction, int IlluminationPercent) GetMoonPhase(DateTime date)
    {
        // Referensi bulan baru: 6 Januari 2000 18:14 UTC
        var refNewMoon = new DateTime(2000, 1, 6, 18, 14, 0, DateTimeKind.Utc);
        double synodicMonth = 29.53058867;
        double days = (date.ToUniversalTime() - refNewMoon).TotalDays;
        double phase = ((days % synodicMonth) + synodicMonth) % synodicMonth;
        double normalized = phase / synodicMonth; // 0..1

        int illum = (int)Math.Round((1.0 - Math.Cos(normalized * 2 * Math.PI)) * 50.0);

        string name =
            phase < 1.84 ? "Bulan Baru" :
            phase < 5.53 ? "Sabit Muda" :
            phase < 9.22 ? "Kuartal Pertama" :
            phase < 12.91 ? "Cembung Muda" :
            phase < 16.61 ? "Purnama" :
            phase < 20.30 ? "Cembung Tua" :
            phase < 23.99 ? "Kuartal Ketiga" :
            phase < 27.68 ? "Sabit Tua" : "Bulan Baru";
        return (name, normalized, illum);
    }

    public sealed record PrayerTime(string Name, TimeSpan Time);

    /// <summary>Daftar kota populer di Indonesia beserta koordinat & zona waktu (WIB/WITA/WIT).</summary>
    public static readonly (string City, double Lat, double Lon, int TzOffset)[] Cities =
    {
        ("Jakarta", -6.2088, 106.8456, 7),
        ("Bandung", -6.9175, 107.6191, 7),
        ("Surabaya", -7.2575, 112.7521, 7),
        ("Yogyakarta", -7.7956, 110.3695, 7),
        ("Semarang", -6.9667, 110.4167, 7),
        ("Medan", 3.5952, 98.6722, 7),
        ("Makassar", -5.1477, 119.4327, 8),
        ("Denpasar", -8.6705, 115.2126, 8),
        ("Balikpapan", -1.2379, 116.8529, 8),
        ("Jayapura", -2.5337, 140.7181, 9),
    };

    /// <summary>Menghitung jadwal 5 waktu sholat berdasarkan rumus astronomi matahari.</summary>
    public static List<PrayerTime> GetPrayerTimes(DateTime date, string cityName)
    {
        double lat = -6.2088, lon = 106.8456;
        int tz = 7;
        foreach (var c in Cities)
        {
            if (string.Equals(c.City, cityName, StringComparison.OrdinalIgnoreCase))
            {
                lat = c.Lat; lon = c.Lon; tz = c.TzOffset;
                break;
            }
        }

        int doy = date.DayOfYear;
        double gamma = 2.0 * Math.PI / 365.0 * (doy - 1);
        // Equation of time (menit) & deklinasi matahari (radian)
        double eqTime = 229.18 * (0.000075 + 0.001868 * Math.Cos(gamma) - 0.032077 * Math.Sin(gamma)
                        - 0.014615 * Math.Cos(2 * gamma) - 0.040849 * Math.Sin(2 * gamma));
        double decl = 0.006918 - 0.399912 * Math.Cos(gamma) + 0.070257 * Math.Sin(gamma)
                      - 0.006758 * Math.Cos(2 * gamma) + 0.000907 * Math.Sin(2 * gamma);

        double latRad = lat * Math.PI / 180.0;
        double noonHours = 12.0 + tz - (lon / 15.0) - (eqTime / 60.0);

        double HourAngle(double angleDeg)
        {
            double aRad = angleDeg * Math.PI / 180.0;
            double cosH = (Math.Sin(aRad) - Math.Sin(latRad) * Math.Sin(decl)) / (Math.Cos(latRad) * Math.Cos(decl));
            cosH = Math.Clamp(cosH, -1.0, 1.0);
            return (Math.Acos(cosH) * 180.0 / Math.PI) / 15.0;
        }

        // Sudut standar Kemenag RI: Subuh -20°, Maghrib -0.833°, Isya -18°
        double subuh = noonHours - HourAngle(-20.0);
        double dzuhur = noonHours + (2.0 / 60.0); // ikhtiyat 2 menit
        // Ashar (panjang bayangan = 1x tinggi benda + bayangan dzuhur)
        double asharAlt = Math.Atan(1.0 / (1.0 + Math.Tan(Math.Abs(latRad - decl)))) * 180.0 / Math.PI;
        double ashar = noonHours + HourAngle(asharAlt);
        double maghrib = noonHours + HourAngle(-0.833);
        double isya = noonHours + HourAngle(-18.0);

        static TimeSpan ToTs(double h)
        {
            int totalMin = (int)Math.Round(h * 60) % (24 * 60);
            if (totalMin < 0) totalMin += 24 * 60;
            return new TimeSpan(totalMin / 60, totalMin % 60, 0);
        }

        return new List<PrayerTime>
        {
            new("Subuh", ToTs(subuh)),
            new("Dzuhur", ToTs(dzuhur)),
            new("Ashar", ToTs(ashar)),
            new("Maghrib", ToTs(maghrib)),
            new("Isya", ToTs(isya)),
        };
    }

    public static (PrayerTime Next, TimeSpan Remaining) GetNextPrayer(DateTime now, string cityName)
    {
        var list = GetPrayerTimes(now.Date, cityName);
        var cur = now.TimeOfDay;
        foreach (var p in list)
        {
            if (p.Time > cur)
                return (p, p.Time - cur);
        }
        // Sudah lewat Isya -> Subuh besok
        var first = list[0];
        return (first, TimeSpan.FromHours(24) - cur + first.Time);
    }
}
