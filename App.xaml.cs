using System;
using System.Threading;
using System.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Kala;

public partial class App : Application
{
    private Mutex? _mutex;
    private Forms.NotifyIcon? _tray;
    private NotchWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Tutup instance Kala lama (atau proses zombie) secara otomatis agar instance baru selalu bisa langsung jalan.
        try
        {
            int currentPid = Environment.ProcessId;
            foreach (var proc in System.Diagnostics.Process.GetProcesses())
            {
                try
                {
                    if (proc.Id != currentPid &&
                        proc.ProcessName.StartsWith("Kala", StringComparison.OrdinalIgnoreCase))
                    {
                        proc.Kill();
                        proc.WaitForExit(1500);
                    }
                }
                catch { }
            }

            // Bersihkan file backup lama jika ada
            foreach (var bak in System.IO.Directory.GetFiles(AppContext.BaseDirectory, "Kala.*.exe"))
            {
                if (!bak.EndsWith("Kala.exe", StringComparison.OrdinalIgnoreCase))
                {
                    try { System.IO.File.Delete(bak); } catch { }
                }
            }
        }
        catch { }

        _mutex = new Mutex(true, "Kala.SingleInstance", out _);

        base.OnStartup(e);

        // Pengaman: catat error ke file log dan jangan biarkan app langsung tertutup.
        DispatcherUnhandledException += (_, args) =>
        {
            LogError(args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogError(args.ExceptionObject as Exception);

        _window = new NotchWindow();
        _window.Show();

        // Default: otomatis jalan saat laptop/Windows menyala (kecuali dimatikan oleh user di menu tray)
        if (_window.Settings.AutoStartWithWindows)
            StartupManager.Set(true);

        CreateTray();
    }

    private void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        var s = _window!.Settings;

        var title = new Forms.ToolStripMenuItem("Kala Pro 0.4") { Enabled = false };

        var openSettings = new Forms.ToolStripMenuItem("Buka Pengaturan & Kustomisasi (⚙)");
        openSettings.Click += (_, _) => _window.SwitchTab("Settings");

        var openShelf = new Forms.ToolStripMenuItem("Buka File Shelf (📁)");
        openShelf.Click += (_, _) => _window.SwitchTab("Shelf");

        var autoHide = new Forms.ToolStripMenuItem("Sembunyikan Panel (Buka saat Hover Atas Tengah)")
        {
            CheckOnClick = true,
            Checked = s.AutoHidePanel,
        };
        autoHide.CheckedChanged += (_, _) => _window.SetAutoHidePanel(autoHide.Checked);

        var floating = new Forms.ToolStripMenuItem("Floating Style (Notch Melayang)")
        {
            CheckOnClick = true,
            Checked = s.FloatingStyle,
        };
        floating.CheckedChanged += (_, _) => _window.SetFloatingStyle(floating.Checked);

        var glass = new Forms.ToolStripMenuItem("Glass Finish (Efek Kaca)")
        {
            CheckOnClick = true,
            Checked = s.GlassStyle,
        };
        glass.CheckedChanged += (_, _) => _window.SetGlassStyle(glass.Checked);

        var scrollVol = new Forms.ToolStripMenuItem("Scroll Notch Tertutup = Atur Volume")
        {
            CheckOnClick = true,
            Checked = s.ScrollVolumeEnabled,
        };
        scrollVol.CheckedChanged += (_, _) => _window.SetScrollVolumeEnabled(scrollVol.Checked);

        var prayerAlerts = new Forms.ToolStripMenuItem("Peringatan Adzan / Waktu Sholat")
        {
            CheckOnClick = true,
            Checked = s.PrayerAlertsEnabled,
        };
        prayerAlerts.CheckedChanged += (_, _) => _window.SetPrayerAlertsEnabled(prayerAlerts.Checked);

        var smartAlerts = new Forms.ToolStripMenuItem("Notifikasi & Suara Peringatan")
        {
            CheckOnClick = true,
            Checked = s.PrayerAndBatteryAlertsEnabled,
        };
        smartAlerts.CheckedChanged += (_, _) => _window.SetPrayerAndBatteryAlertsEnabled(smartAlerts.Checked);

        // Submenu Status Ring
        var ringMenu = new Forms.ToolStripMenuItem("Status Ring (Cincin Jam)");
        var ringNone = new Forms.ToolStripMenuItem("Nonaktif") { Checked = s.StatusRingMode == "None" };
        var ringBat = new Forms.ToolStripMenuItem("Baterai") { Checked = s.StatusRingMode == "Battery" };
        var ringWat = new Forms.ToolStripMenuItem("Target Air Minum") { Checked = s.StatusRingMode == "Water" };

        void UpdateRingChecks(string mode)
        {
            ringNone.Checked = mode == "None";
            ringBat.Checked = mode == "Battery";
            ringWat.Checked = mode == "Water";
            _window.SetStatusRingMode(mode);
        }
        ringNone.Click += (_, _) => UpdateRingChecks("None");
        ringBat.Click += (_, _) => UpdateRingChecks("Battery");
        ringWat.Click += (_, _) => UpdateRingChecks("Water");
        ringMenu.DropDownItems.AddRange(new Forms.ToolStripItem[] { ringNone, ringBat, ringWat });

        // Submenu Tema Warna
        var themeMenu = new Forms.ToolStripMenuItem("Tema Warna");
        foreach (var preset in Theme.Presets)
        {
            var item = new Forms.ToolStripMenuItem(preset.Name)
            {
                Tag = preset.Key,
                Checked = string.Equals(s.ThemePreset, preset.Key, StringComparison.OrdinalIgnoreCase)
            };
            string capturedKey = preset.Key;
            item.Click += (_, _) => _window.SetThemePreset(capturedKey);
            themeMenu.DropDownItems.Add(item);
        }

        var startup = new Forms.ToolStripMenuItem("Mulai bersama Windows")
        {
            CheckOnClick = true,
            Checked = s.AutoStartWithWindows,
        };
        startup.CheckedChanged += (_, _) =>
        {
            _window.Settings.AutoStartWithWindows = startup.Checked;
            _window.Settings.Save();
            StartupManager.Set(startup.Checked);
        };

        var exit = new Forms.ToolStripMenuItem("Keluar");
        exit.Click += (_, _) => ExitApp();

        // Sinkronkan centang saat menu dibuka
        menu.Opening += (_, _) =>
        {
            autoHide.Checked = _window.Settings.AutoHidePanel;
            floating.Checked = _window.Settings.FloatingStyle;
            glass.Checked = _window.Settings.GlassStyle;
            scrollVol.Checked = _window.Settings.ScrollVolumeEnabled;
            prayerAlerts.Checked = _window.Settings.PrayerAlertsEnabled;
            smartAlerts.Checked = _window.Settings.PrayerAndBatteryAlertsEnabled;
            ringNone.Checked = _window.Settings.StatusRingMode == "None";
            ringBat.Checked = _window.Settings.StatusRingMode == "Battery";
            ringWat.Checked = _window.Settings.StatusRingMode == "Water";
            startup.Checked = _window.Settings.AutoStartWithWindows;

            foreach (Forms.ToolStripMenuItem ti in themeMenu.DropDownItems)
            {
                ti.Checked = string.Equals(_window.Settings.ThemePreset, ti.Tag as string, StringComparison.OrdinalIgnoreCase);
            }
        };

        menu.Items.Add(title);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(openSettings);
        menu.Items.Add(openShelf);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(autoHide);
        menu.Items.Add(floating);
        menu.Items.Add(glass);
        menu.Items.Add(ringMenu);
        menu.Items.Add(themeMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(scrollVol);
        menu.Items.Add(prayerAlerts);
        menu.Items.Add(smartAlerts);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(startup);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exit);

        _tray = new Forms.NotifyIcon
        {
            Icon = CreateTrayIcon(),
            Text = "Kala Pro",
            Visible = true,
            ContextMenuStrip = menu,
        };

        _window.ThemeChanged += () =>
        {
            try
            {
                if (_tray != null)
                    _tray.Icon = CreateTrayIcon();
            }
            catch { }
        };
    }

    /// <summary>Menggambar ikon tray berbentuk pil dengan gradien warna tema aktif.</summary>
    private static Drawing.Icon CreateTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            var rect = new Drawing.RectangleF(2, 9, 28, 14);
            using var path = new Drawing.Drawing2D.GraphicsPath();
            float d = rect.Height;
            path.AddArc(rect.X, rect.Y, d, d, 90, 180);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 180);
            path.CloseFigure();

            var c1 = Theme.AccentColor;
            var c2 = Theme.Blue;
            using var brush = new Drawing.Drawing2D.LinearGradientBrush(
                rect,
                Drawing.Color.FromArgb(c1.R, c1.G, c1.B),
                Drawing.Color.FromArgb(c2.R, c2.G, c2.B),
                0f);
            g.FillPath(brush, path);
        }

        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    private static void LogError(Exception? ex)
    {
        try
        {
            string msg = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n";
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "error.log"), msg);
            }
            catch { }
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kala");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "error.log"), msg);
        }
        catch { }
    }

    private void ExitApp()
    {
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        _window?.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
