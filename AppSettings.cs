using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Kala;

public sealed class TodoItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Time { get; set; } = "09:00"; // HH:mm
    public string Date { get; set; } = DateTime.Now.ToString("yyyy-MM-dd");
    public bool IsDone { get; set; }
}

/// <summary>Pengaturan dan data lokal aplikasi, disimpan di %APPDATA%\Kala\settings.json.</summary>
public sealed class AppSettings
{
    [System.Text.Json.Serialization.JsonIgnore]
    public static bool ReadOnly { get; set; }

    public string LastTab { get; set; } = "Music";

    // --- Visual & Perilaku ---
    public bool AutoStartWithWindows { get; set; } = true;
    public bool LyricsOn { get; set; } = true;
    public bool FloatingStyle { get; set; } = false;
    public bool GlassStyle { get; set; } = false;
    public bool AutoHidePanel { get; set; } = false;
    public bool MinimalNotch { get; set; } = false;
    public string StatusRingMode { get; set; } = "Battery"; // None, Battery, Water

    // --- Tahap 3: Maskot, HUD Overlay, Kustomisasi & File Shelf ---
    public bool MascotEnabled { get; set; } = true;
    public bool HudOverlayEnabled { get; set; } = true;
    public bool ScrollVolumeEnabled { get; set; } = true;
    public bool PrayerAlertsEnabled { get; set; } = true;
    public bool PrayerAndBatteryAlertsEnabled { get; set; } = true;
    public bool AlertSoundEnabled { get; set; } = true;
    public string ThemePreset { get; set; } = "KalaBlue"; // KalaBlue, Cosmic, Emerald, Sakura, Sunset, Monochrome
    public int MonitorIndex { get; set; } = 0;
    public double NotchScale { get; set; } = 1.0; // 0.9, 1.0, 1.1, 1.2
    public int HorizontalOffset { get; set; } = 0; // -250 .. +250 px
    public List<string> ShelfFiles { get; set; } = new();

    // --- Widgets (2 slot) ---
    public string WidgetSlot1 { get; set; } = "Week";      // Week, Prayer, Water, Focus, WorldClock, Battery, Moon, Countdown
    public string WidgetSlot2 { get; set; } = "Battery";

    // --- Water Reminder ---
    public int WaterGoalMl { get; set; } = 1500;
    public int WaterCupMl { get; set; } = 250;
    public int WaterTodayMl { get; set; } = 0;
    public string WaterDate { get; set; } = DateTime.Now.ToString("yyyy-MM-dd");

    // --- Focus / Pomodoro ---
    public int FocusMinutesToday { get; set; } = 0;
    public int FocusSessionsToday { get; set; } = 0;
    public string FocusDate { get; set; } = DateTime.Now.ToString("yyyy-MM-dd");

    // --- Prayer / Kota ---
    public string PrayerCity { get; set; } = "Jakarta";
    public double Latitude { get; set; } = -6.2088;
    public double Longitude { get; set; } = 106.8456;

    // --- World Clock & Countdown ---
    public string WorldClockCity { get; set; } = "Tokyo";
    public double WorldClockOffsetHours { get; set; } = 9.0;
    public string CountdownTitle { get; set; } = "Tahun Baru";
    public string CountdownDate { get; set; } = new DateTime(DateTime.Now.Year + 1, 1, 1).ToString("yyyy-MM-dd");

    // --- To-Do List ---
    public List<TodoItem> Todos { get; set; } = new();

    public void CheckDailyReset()
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        bool changed = false;
        if (WaterDate != today)
        {
            WaterDate = today;
            WaterTodayMl = 0;
            changed = true;
        }
        if (FocusDate != today)
        {
            FocusDate = today;
            FocusMinutesToday = 0;
            FocusSessionsToday = 0;
            changed = true;
        }
        if (NotchScale < 0.8 || NotchScale > 1.4)
        {
            NotchScale = 1.0;
            changed = true;
        }
        if (!MascotEnabled)
        {
            MascotEnabled = true;
            changed = true;
        }
        if (!HudOverlayEnabled)
        {
            HudOverlayEnabled = true;
            changed = true;
        }
        if (MinimalNotch)
        {
            MinimalNotch = false;
            changed = true;
        }
        if (changed) Save();
    }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kala", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
                s.CheckDailyReset();
                return s;
            }
        }
        catch
        {
            // File rusak -> pakai default.
        }

        var def = new AppSettings();
        def.Todos.Add(new TodoItem { Title = "Coba fitur Kala", Time = "10:00", Date = DateTime.Now.ToString("yyyy-MM-dd") });
        def.Todos.Add(new TodoItem { Title = "Atur 2 Widget favorit", Time = "14:00", Date = DateTime.Now.ToString("yyyy-MM-dd") });
        def.Save();
        return def;
    }

    public void Save()
    {
        if (ReadOnly) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Abaikan.
        }
    }
}
