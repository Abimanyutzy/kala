using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Kala.Services;
using Forms = System.Windows.Forms;

namespace Kala;

public partial class NotchWindow : Window
{
    // Ukuran notch (DIP)
    private const double ClosedH = 35, MinimalH = 6, HiddenH = 0, OpenH = 204;
    private const double ClosedR = 17, OpenR = 26;
    private const double ClosedIdleW = 204, ClosedMediaW = 280, ClosedHudW = 260, ClosedLyricW = 440;
    private const double OpenW = 540, OpenLyricsW = 840;

    private static readonly (string Key, string Label)[] WidgetCatalog =
    {
        ("Week",       "Minggu Ini"),
        ("Prayer",     "Jadwal Sholat"),
        ("Water",      "Hidrasi"),
        ("Focus",      "Pomodoro Fokus"),
        ("WorldClock", "Jam Dunia"),
        ("Battery",    "Baterai"),
        ("Moon",       "Fase Bulan"),
        ("Countdown",  "Hitung Mundur"),
    };

    private static readonly string[] TabOrder = { "Music", "Widgets", "Todo", "Clipboard", "Shelf" };
    private static readonly (double Scale, string Label)[] ScaleChoices =
    {
        (0.9, "90%"),
        (1.0, "100%"),
        (1.1, "110%"),
        (1.2, "120%"),
    };
    private static readonly (string Mode, string Label)[] RingChoices =
    {
        ("None",    "Mati"),
        ("Battery", "Baterai"),
        ("Water",   "Air"),
    };

    private static readonly string[] MascotGreetings =
    {
        "Tidak ada musik yang diputar.",
        "Scroll di atas notch tertutup untuk mengatur volume.",
        "Tarik file ke notch untuk menyimpannya di Shelf.",
        "Klik tengah pada notch tertutup untuk bisukan audio.",
        "Nyalakan timer fokus Pomodoro dari tab Widget."
    };

    private readonly MediaService _media;
    private readonly ClipboardService _clipboard = new();
    private readonly SystemHudService _hudService = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly DispatcherTimer _tick = new();
    private readonly DispatcherTimer _hover = new();
    private readonly DispatcherTimer _backdropTimer = new();
    private readonly DispatcherTimer _hudPollTimer = new();
    private readonly SolidColorBrush _accent;
    private readonly CultureInfo _id = new("id-ID");
    private readonly TextBlock[] _lyricLines;
    private readonly List<ScaleTransform> _barScales = new();
    private readonly Random _rng = new();
    private readonly Stopwatch _renderClock = Stopwatch.StartNew();

    private bool _expanded, _wantExpanded, _barsRunning, _liveLyric;
    private bool? _lastPlayState;
    private double _targetW = -1, _targetH = -1;
    private DateTime _animatingUntil = DateTime.MinValue;
    private string _activeTab = "Music";
    private string _selectedTodoDate = DateTime.Now.ToString("yyyy-MM-dd");

    // Pomodoro state
    private bool _pomoRunning;
    private int _pomoSecondsLeft = 25 * 60;
    private DateTime _lastPomoTick = DateTime.Now;

    private BitmapSource? _shownThumb;
    private Color _shownAccent;

    private List<LyricLine>? _lyrics;
    private string _lyricsTrackKey = "", _lyricsStatus = "";
    private int _lyricIdx = int.MinValue;
    private int _lyricsReqId;
    private double _lyricsLoadedDurationSec = -1;
    private int _lyricsRetryCount;
    private DateTime _nextLyricsRetryAt = DateTime.MinValue;
    private int _syncTickCounter;

    // Peringatan jatuh tempo agenda (Due Date Warning)
    private readonly HashSet<string> _notifiedDueTodoIds = new();
    private readonly HashSet<string> _notifiedSoonTodoIds = new();
    private string? _customTodoWarning;
    private bool _warningDismissedForCurrentSelection;
    private string? _compactDueAlertText;
    private DateTime _compactDueAlertUntil = DateTime.MinValue;
    private int _lastDueCheckSecond = -1;

    // Notifikasi halus Waktu Sholat & Baterai Lemah
    private readonly HashSet<string> _notifiedPrayerKeys = new();
    private string? _compactSmartAlertText;
    private Brush _compactSmartAlertBrush = Theme.AccentSoft;
    private DateTime _compactSmartAlertUntil = DateTime.MinValue;
    private bool? _lastBatteryCharging;
    private bool _warnedBatteryLow20;
    private bool _warnedBatteryCritical10;

    // HUD Overlay state
    private DateTime _hudActiveUntil = DateTime.MinValue;
    private bool _wasHudActive;

    // Maskot VSync Per-Frame state (halus 60-144 FPS tanpa patah-patah)
    private bool _mascotRenderHooked;
    private double _lastRenderSec;
    private Point _lastCursorPx;
    private DateTime _lastCursorMoveAt = DateTime.Now;
    private DateTime _nextMascotBlinkAt = DateTime.Now.AddSeconds(2.8);
    private bool _mascotSleeping;
    private double _cachedDpiX = 1.0, _cachedDpiY = 1.0;
    private double _cachedNotchCenterPxX = 500, _cachedNotchCenterPxY = 20;
    private double _saccadeX, _saccadeY;
    private DateTime _nextSaccadeAt = DateTime.Now.AddSeconds(1.8);
    private int _mascotGreetingIdx;
    private bool _updatingSettingsUi;

    // File Shelf Drag & Drop state
    private bool _isDraggingFromShelf;
    private Point _shelfDragStartPt;
    private int _testChimeCycle;

    // Liquid Glass Zero-Allocation Reusable Backdrop state
    private WriteableBitmap? _glassWriteableBmp;
    private ulong _lastGlassBackdropHash;
    private int _glassCaptureInFlight;
    private int _lastIntroCountdownSec = -1;

    public event Action? ThemeChanged;

    public AppSettings Settings => _settings;

    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius), typeof(double), typeof(NotchWindow),
        new PropertyMetadata(ClosedR, (d, e) => ((NotchWindow)d).ApplyCornerRadius((double)e.NewValue)));

    public double Radius
    {
        get => (double)GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    public NotchWindow()
    {
        Theme.ApplyPreset(_settings.ThemePreset);
        _shownAccent = Theme.AccentColor;
        _accent = new SolidColorBrush(Theme.AccentColor);

        InitializeComponent();
        SyncThemeDynamicResources();

        _activeTab = string.IsNullOrWhiteSpace(_settings.LastTab) ? "Music" : _settings.LastTab;

        _media = new MediaService(Dispatcher);
        _media.Changed += OnMediaChanged;

        TrackFill.Background = _accent;
        foreach (var child in Bars.Children)
        {
            if (child is not Rectangle r) continue;
            var st = new ScaleTransform(1, 0.25);
            r.Fill = _accent;
            r.RenderTransformOrigin = new Point(0.5, 0.5);
            r.RenderTransform = st;
            _barScales.Add(st);
        }

        _lyricLines = new[] { Lyric0, Lyric1, Lyric2, Lyric3, Lyric4 };
        foreach (var line in _lyricLines)
        {
            line.MouseLeftButtonUp += (s, _) =>
            {
                if (((TextBlock)s).Tag is TimeSpan t) _media.Seek(t);
            };
        }

        // Hover anti-getar
        Root.MouseEnter += (_, _) => ScheduleHover(true, 18);
        TopHoverZone.MouseEnter += (_, _) => ScheduleHover(true, 15);
        Root.MouseLeave += (_, _) =>
        {
            if (TodoTitleInput.IsKeyboardFocused || TodoTimeInput.IsKeyboardFocused)
            {
                Keyboard.ClearFocus();
                Native.AllowKeyboardFocus(this, false);
            }
            DragDropHighlightBorder.Visibility = Visibility.Collapsed;
            ScheduleHover(false, 250);
        };
        _hover.Tick += (_, _) =>
        {
            _hover.Stop();
            if (_expanded == _wantExpanded) return;
            _expanded = _wantExpanded;
            ApplyShape();
        };

        // Scroll roda mouse: pindah tab saat terbuka, atau atur Volume sistem saat tertutup
        Root.PreviewMouseWheel += OnNotchMouseWheel;

        // Klik tengah pada notch tertutup untuk Mute / Unmute
        Compact.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle && !_expanded && _settings.ScrollVolumeEnabled)
            {
                _hudService.ToggleMute();
                e.Handled = true;
            }
        };

        // Klik Status Ring saat tertutup untuk ganti mode Baterai <-> Air
        StatusRingHost.MouseLeftButtonUp += (_, _) =>
        {
            string next = _settings.StatusRingMode == "Battery" ? "Water" : "Battery";
            SetStatusRingMode(next);
        };

        // Interaksi klik pada Maskot
        CompactMascot.MouseLeftButtonUp += (_, _) => TriggerMascotBlink(doubleBlink: true, bounce: false);
        IdleMascotCard.MouseLeftButtonUp += (_, _) =>
        {
            TriggerMascotBlink(doubleBlink: true, bounce: true);
            _mascotGreetingIdx = (_mascotGreetingIdx + 1) % MascotGreetings.Length;
            IdleMascotStatusText.Text = MascotGreetings[_mascotGreetingIdx];
        };

        // Navigasi Tab
        TabMusicBtn.Click += (_, _) => SwitchTab("Music");
        TabWidgetsBtn.Click += (_, _) => SwitchTab("Widgets");
        TabTodoBtn.Click += (_, _) => SwitchTab("Todo");
        TabClipBtn.Click += (_, _) => SwitchTab("Clipboard");
        TabShelfBtn.Click += (_, _) => SwitchTab("Shelf");
        SettingsBtn.Click += (_, _) => SwitchTab(_activeTab == "Settings" ? _settings.LastTab : "Settings");

        CollapseBtn.Click += (_, _) =>
        {
            SetAutoHidePanel(!_settings.AutoHidePanel);
            if (_settings.AutoHidePanel)
            {
                _wantExpanded = false;
                _expanded = false;
                ApplyShape(force: true);
            }
        };

        // Kontrol Musik
        PrevBtn.Click += (_, _) => _media.Previous();
        NextBtn.Click += (_, _) => _media.Next();
        PlayPauseBtn.Click += (_, _) => _media.TogglePlayPause();
        LyricsBtn.Click += (_, _) => ToggleLyrics();
        Track.MouseLeftButtonDown += OnTrackClick;

        // Kontrol Widgets
        Widget1PickBtn.Click += (_, _) => OpenWidgetPickerMenu(1, Widget1PickBtn);
        Widget2PickBtn.Click += (_, _) => OpenWidgetPickerMenu(2, Widget2PickBtn);
        Widget1CycleBtn.Click += (_, _) => CycleWidget(1);
        Widget2CycleBtn.Click += (_, _) => CycleWidget(2);

        // Kontrol To-Do Calendar
        TodoTimeInput.Text = DateTime.Now.AddMinutes(30).ToString("HH:mm");
        TodoTitleInput.GotMouseCapture += (_, _) => { Native.AllowKeyboardFocus(this, true); TodoTitleInput.Focus(); };
        TodoTimeInput.GotMouseCapture += (_, _) => { Native.AllowKeyboardFocus(this, true); TodoTimeInput.Focus(); };
        TodoTitleInput.TextChanged += (_, _) =>
        {
            TodoPlaceholder.Visibility = string.IsNullOrEmpty(TodoTitleInput.Text) ? Visibility.Visible : Visibility.Collapsed;
            UpdateTodoWarningBanner();
        };
        TodoTimeInput.TextChanged += (_, _) =>
        {
            _warningDismissedForCurrentSelection = false;
            UpdateTodoWarningBanner();
        };
        TodoTitleInput.KeyDown += (_, e) => { if (e.Key == Key.Enter) AddTodoFromInput(); };
        TodoTimeInput.KeyDown += (_, e) => { if (e.Key == Key.Enter) AddTodoFromInput(); };
        TodoAddBtn.Click += (_, _) => AddTodoFromInput();
        TodoWarningCloseBtn.MouseLeftButtonUp += (_, _) =>
        {
            _customTodoWarning = null;
            _warningDismissedForCurrentSelection = true;
            TodoWarningBanner.Visibility = Visibility.Collapsed;
        };

        var startupNow = DateTime.Now;
        foreach (var existing in _settings.Todos)
        {
            if (!existing.IsDone && TryGetTodoDueDateTime(existing.Date, existing.Time, out var dueAt))
            {
                if ((startupNow - dueAt).TotalMinutes > 120)
                    _notifiedDueTodoIds.Add(existing.Id);
                if ((dueAt - startupNow).TotalMinutes < 14.0)
                    _notifiedSoonTodoIds.Add(existing.Id);
            }
        }

        // Tandai waktu sholat yang sudah lewat (> 2 menit lalu) agar tidak memicu notifikasi susulan saat aplikasi baru dibuka
        string startupDayKey = startupNow.ToString("yyyy-MM-dd");
        foreach (var p in SystemInfoService.GetPrayerTimes(startupNow.Date, _settings.PrayerCity))
        {
            double diffMins = (p.Time - startupNow.TimeOfDay).TotalMinutes;
            if (diffMins < 8.5)
                _notifiedPrayerKeys.Add($"{startupDayKey}:{p.Name}:soon");
            if (diffMins < -2.0)
                _notifiedPrayerKeys.Add($"{startupDayKey}:{p.Name}:due");
        }

        // Kontrol Clipboard
        ClipClearBtn.Click += (_, _) => _clipboard.Clear();
        _clipboard.Changed += () => Dispatcher.BeginInvoke(RenderClipboardPage);

        // Kontrol File Shelf & Pengaturan
        SetupFileShelfEvents();
        SetupSettingsPageEvents();

        // HUD Service Event & Polling ringan (110ms, terpisah dari render loop maskot)
        _hudService.HudTriggered += ev => Dispatcher.BeginInvoke(() => OnSystemHudTriggered(ev));
        _hudPollTimer.Interval = TimeSpan.FromMilliseconds(110);
        _hudPollTimer.Tick += (_, _) => OnHudPollTick();

        // Timer backdrop Frosted Glass (220ms di background thread agar hemat RAM/CPU & tidak mengganggu animasi hover)
        _backdropTimer.Interval = TimeSpan.FromMilliseconds(220);
        _backdropTimer.Tick += (_, _) =>
        {
            CaptureGlassBackdrop();
        };

        _tick.Tick += (_, _) => Tick();

        SourceInitialized += (_, _) =>
        {
            Native.MakeOverlay(this);
            _clipboard.Attach(this);
            _hudService.AttachWindow(this);
        };
        Deactivated += (_, _) => Native.EnsureTopmost(this);
        Loaded += async (_, _) =>
        {
            Native.EnsureTopmost(this);
            ApplyNotchScale(animate: false);
            PositionWindow();
            ApplyVisualStyle();
            SwitchTab(_activeTab);
            RenderWidgets();
            RenderTodoCalendar();
            RenderClipboardPage();
            RenderShelfPage();
            RenderSettingsPage();
            _hudPollTimer.Start();
            UpdateMascotRenderHook();
            await _media.InitAsync();
        };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(PositionWindow);

        UpdateLyricsButton();
        OnMediaChanged();
    }

    private void SyncThemeDynamicResources()
    {
        Resources["AccentBrush"] = Theme.Accent;
        Resources["AccentSoftBrush"] = Theme.AccentSoft;
        Resources["AccentTintBrush"] = Theme.AccentTint;
    }

    // ================= Multi-Monitor, Posisi & Skala Notch =================

    public void PositionWindow()
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _cachedDpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            _cachedDpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            var screens = Forms.Screen.AllScreens;
            if (screens.Length == 0)
            {
                Left = (SystemParameters.PrimaryScreenWidth - Width) / 2 + _settings.HorizontalOffset;
                Top = 0;
            }
            else
            {
                int idx = Math.Clamp(_settings.MonitorIndex, 0, screens.Length - 1);
                if (idx != _settings.MonitorIndex)
                {
                    _settings.MonitorIndex = idx;
                    _settings.Save();
                }

                var screen = screens[idx];
                double screenLeftDip = screen.Bounds.Left / _cachedDpiX;
                double screenTopDip = screen.Bounds.Top / _cachedDpiY;
                double screenWidthDip = screen.Bounds.Width / _cachedDpiX;

                Left = screenLeftDip + (screenWidthDip - Width) / 2.0 + _settings.HorizontalOffset;
                Top = screenTopDip;
            }
        }
        catch
        {
            Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
            Top = 0;
        }

        _cachedNotchCenterPxX = (Left + Width / 2.0) * _cachedDpiX;
        _cachedNotchCenterPxY = (Top + 20.0) * _cachedDpiY;
    }

    public void ApplyNotchScale(bool animate = true)
    {
        double scale = Math.Clamp(_settings.NotchScale, 0.85, 1.30);
        if (!animate)
        {
            RootScaleTransform.ScaleX = scale;
            RootScaleTransform.ScaleY = scale;
            return;
        }
        var dur = TimeSpan.FromMilliseconds(220);
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        RootScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, dur) { EasingFunction = ease });
        RootScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, dur) { EasingFunction = ease });
    }

    public void SetThemePreset(string presetKey)
    {
        _settings.ThemePreset = presetKey;
        _settings.Save();
        Theme.ApplyPreset(presetKey);
        SyncThemeDynamicResources();

        if (!_media.HasMedia)
        {
            _shownAccent = Theme.AccentColor;
            _accent.Color = Theme.AccentColor;
        }

        ApplyVisualStyle();
        UpdateTabHighlight();
        UpdateLyricsButton();
        UpdateStatusRing();
        RenderWidgets();
        RenderTodoCalendar();
        RenderShelfPage();
        RenderSettingsPage();
        ThemeChanged?.Invoke();
    }

    public void SetScrollVolumeEnabled(bool enabled)
    {
        _settings.ScrollVolumeEnabled = enabled;
        _settings.Save();
        RenderSettingsPage();
    }

    public void SetPrayerAlertsEnabled(bool enabled)
    {
        _settings.PrayerAlertsEnabled = enabled;
        _settings.Save();
        if (!enabled && _compactSmartAlertText != null &&
            (_compactSmartAlertText.Contains("Sholat", StringComparison.OrdinalIgnoreCase) ||
             _compactSmartAlertText.Contains("menuju", StringComparison.OrdinalIgnoreCase)))
        {
            _compactSmartAlertText = null;
            _compactSmartAlertUntil = DateTime.MinValue;
        }
        UpdateIdleDashboard();
        RenderSettingsPage();
        ApplyShape();
    }

    public void SetPrayerAndBatteryAlertsEnabled(bool enabled)
    {
        _settings.PrayerAndBatteryAlertsEnabled = enabled;
        _settings.AlertSoundEnabled = enabled;
        _settings.Save();
        if (!enabled)
        {
            _compactSmartAlertText = null;
            _compactSmartAlertUntil = DateTime.MinValue;
        }
        RenderSettingsPage();
        ApplyShape();
    }

    private void ScheduleHover(bool open, int delayMs)
    {
        _wantExpanded = open;
        if (_expanded == open)
        {
            _hover.Stop();
            return;
        }
        _hover.Stop();
        _hover.Interval = TimeSpan.FromMilliseconds(delayMs);
        _hover.Start();
    }

    private void OnNotchMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_expanded)
        {
            if (_settings.ScrollVolumeEnabled)
            {
                int step = e.Delta > 0 ? 2 : -2;
                _hudService.StepMasterVolume(step);
                e.Handled = true;
            }
            return;
        }

        if (PageTodo.IsVisible && TodoListStack.IsMouseOver) return;
        if (PageClipboard.IsVisible && ClipboardStack.IsMouseOver) return;
        if (PageShelf.IsVisible && ShelfScrollViewer.IsMouseOver) return;
        if (PageSettings.IsVisible && PageSettings.IsMouseOver) return;

        int cur = Array.IndexOf(TabOrder, _activeTab);
        if (cur < 0) cur = 0;
        int next = e.Delta < 0
            ? (cur + 1) % TabOrder.Length
            : (cur - 1 + TabOrder.Length) % TabOrder.Length;
        SwitchTab(TabOrder[next]);
        e.Handled = true;
    }

    // ================= HUD Overlay & Maskot VSync Rendering =================

    private void OnHudPollTick()
    {
        Native.KeepAboveAllApps(this);

        var now = DateTime.Now;
        _hudService.Poll();

        bool hudActive = now < _hudActiveUntil;
        if (hudActive != _wasHudActive)
        {
            _wasHudActive = hudActive;
            CompactHudPanel.Visibility = hudActive ? Visibility.Visible : Visibility.Collapsed;
            CompactNormalRow.Visibility = hudActive ? Visibility.Collapsed : Visibility.Visible;
            ApplyShape();
        }
    }

    private void OnSystemHudTriggered(HudEvent ev)
    {
        if (ev.IconIsGlyph)
        {
            HudIconText.Text = ev.Icon;
            HudIconText.Visibility = Visibility.Visible;
            HudKeyCap.Visibility = Visibility.Collapsed;
        }
        else
        {
            HudKeyCapText.Text = ev.Icon;
            HudKeyCap.BorderBrush = ev.IsActive ? Theme.Accent : Theme.Mist;
            HudKeyCap.Background = ev.IsActive ? Theme.AccentTint : Brushes.Transparent;
            HudKeyCap.Visibility = Visibility.Visible;
            HudIconText.Visibility = Visibility.Collapsed;
        }

        if (ev.Ratio.HasValue)
        {
            HudLabelText.Visibility = Visibility.Collapsed;
            HudBarHost.Visibility = Visibility.Visible;
            double targetScale = Math.Clamp(ev.Ratio.Value, 0, 1);
            HudBarScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(95))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            HudValueText.Text = ev.ValueText;
            HudValueText.Foreground = Theme.Ink;
        }
        else
        {
            HudBarHost.Visibility = Visibility.Collapsed;
            HudLabelText.Text = ev.Label;
            HudLabelText.Visibility = Visibility.Visible;
            HudValueText.Text = ev.ValueText;
            HudValueText.Foreground = ev.IsActive ? Theme.AccentSoft : Theme.Faint;
        }

        _hudActiveUntil = DateTime.Now.AddSeconds(1.9);
        if (!_wasHudActive)
        {
            _wasHudActive = true;
            CompactHudPanel.Visibility = Visibility.Visible;
            CompactNormalRow.Visibility = Visibility.Collapsed;
            ApplyShape();
        }
    }

    private void UpdateMascotVisibility()
    {
        bool hasArt = _media.HasMedia && _shownThumb != null;
        CompactMascot.Visibility = !hasArt ? Visibility.Visible : Visibility.Collapsed;
        IdleMascotCard.Visibility = Visibility.Visible;
        UpdateMascotRenderHook();
    }

    private void UpdateMascotRenderHook()
    {
        bool compactVisible = !_expanded && CompactMascot.Visibility == Visibility.Visible;
        bool idleVisible = _expanded && _activeTab == "Music" && !_media.HasMedia;
        bool shouldHook = IsLoaded && (compactVisible || idleVisible);
        if (shouldHook && !_mascotRenderHooked)
        {
            _lastRenderSec = _renderClock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnMascotCompositionRendering;
            _mascotRenderHooked = true;
        }
        else if (!shouldHook && _mascotRenderHooked)
        {
            CompositionTarget.Rendering -= OnMascotCompositionRendering;
            _mascotRenderHooked = false;
        }
    }

    /// <summary>
    /// Dipanggil tepat pada setiap frame VSync WPF (60-144Hz) menggunakan exponential damping berbasis delta-time (dt)
    /// sehingga gerakan lirikan mata 100% mulus tanpa patah-patah.
    /// </summary>
    private void OnMascotCompositionRendering(object? sender, EventArgs e)
    {
        double nowSec = _renderClock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(nowSec - _lastRenderSec, 0.001, 0.08);
        _lastRenderSec = nowSec;

        bool compactVisible = !_expanded && CompactMascot.IsVisible;
        bool idleVisible = _expanded && _activeTab == "Music" && !_media.HasMedia && IdleMascotCard.IsVisible;
        if (!compactVisible && !idleVisible) return;

        var now = DateTime.Now;
        Point curPx = SystemHudService.GetCursorScreenPixel();

        if (Math.Abs(curPx.X - _lastCursorPx.X) > 1.5 || Math.Abs(curPx.Y - _lastCursorPx.Y) > 1.5)
        {
            _lastCursorPx = curPx;
            _lastCursorMoveAt = now;
            if (_mascotSleeping)
            {
                _mascotSleeping = false;
                AnimateMascotSleepState(sleeping: false);
            }
        }

        bool wantSleep = (now - _lastCursorMoveAt).TotalSeconds > 25 && !_media.IsPlaying;
        if (wantSleep != _mascotSleeping)
        {
            _mascotSleeping = wantSleep;
            AnimateMascotSleepState(_mascotSleeping);
        }

        // Micro-saccade halus saat kursor diam tapi belum tidur agar maskot terasa hidup
        if (!_mascotSleeping && (now - _lastCursorMoveAt).TotalSeconds > 2.2)
        {
            if (now >= _nextSaccadeAt)
            {
                _nextSaccadeAt = now.AddMilliseconds(_rng.Next(1400, 3200));
                _saccadeX = (_rng.NextDouble() - 0.5) * 2.2;
                _saccadeY = (_rng.NextDouble() - 0.5) * 1.2;
            }
        }
        else
        {
            _saccadeX = 0;
            _saccadeY = 0;
        }

        // Kedipan alami setiap 3.0 - 6.2 detik
        if (!_mascotSleeping && now >= _nextMascotBlinkAt)
        {
            _nextMascotBlinkAt = now.AddMilliseconds(_rng.Next(3000, 6200));
            TriggerMascotBlink(doubleBlink: _rng.Next(0, 5) == 0, bounce: false);
        }

        double dx = curPx.X - _cachedNotchCenterPxX;
        double dy = curPx.Y - _cachedNotchCenterPxY;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        double factor = Math.Clamp(dist / 340.0, 0, 1);

        double ux = dist > 1 ? (dx / dist) * factor : 0;
        double uy = dist > 1 ? (dy / dist) * factor : 0;

        if (_mascotSleeping)
        {
            ux = 0;
            uy = 0.25;
        }

        // Frame-rate independent exponential smoothing: alpha = 1 - exp(-speed * dt)
        double alpha = 1.0 - Math.Exp(-20.0 * dt);

        if (compactVisible)
        {
            double tx = Math.Clamp(ux * 3.8 + _saccadeX * 0.7, -3.8, 3.8);
            double ty = Math.Clamp(uy * 2.3 + _saccadeY * 0.7, -1.8, 2.5);
            MascotLook.X += (tx - MascotLook.X) * alpha;
            MascotLook.Y += (ty - MascotLook.Y) * alpha;
        }

        if (idleVisible)
        {
            double tx = Math.Clamp(ux * 6.0 + _saccadeX, -6.0, 6.0);
            double ty = Math.Clamp(uy * 3.6 + _saccadeY, -3.0, 3.8);
            IdleLook.X += (tx - IdleLook.X) * alpha;
            IdleLook.Y += (ty - IdleLook.Y) * alpha;
        }
    }

    private void AnimateMascotSleepState(bool sleeping)
    {
        double targetScaleY = sleeping ? 0.16 : 1.0;
        double targetOpacity = sleeping ? 0.55 : 1.0;
        var dur = TimeSpan.FromMilliseconds(260);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

        MascotSleep.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScaleY, dur) { EasingFunction = ease });
        IdleSleep.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScaleY, dur) { EasingFunction = ease });
        MascotEyes.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, dur));
        IdleMascotEyes.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, dur));
    }

    private void TriggerMascotBlink(bool doubleBlink, bool bounce)
    {
        var blinkAnim = new DoubleAnimation(1.0, 0.08, TimeSpan.FromMilliseconds(68))
        {
            AutoReverse = true,
            RepeatBehavior = doubleBlink ? new RepeatBehavior(2) : new RepeatBehavior(1),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Timeline.SetDesiredFrameRate(blinkAnim, 90);
        MascotBlink.BeginAnimation(ScaleTransform.ScaleYProperty, blinkAnim);
        IdleBlink.BeginAnimation(ScaleTransform.ScaleYProperty, blinkAnim);

        if (bounce)
        {
            var bounceAnim = new DoubleAnimation(0, -3.2, TimeSpan.FromMilliseconds(110))
            {
                AutoReverse = true,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            Timeline.SetDesiredFrameRate(bounceAnim, 90);
            IdleBounce.BeginAnimation(TranslateTransform.YProperty, bounceAnim);
        }
    }

    // ================= File Shelf (Drag & Drop) =================

    private void SetupFileShelfEvents()
    {
        PreviewDragEnter += OnNotchDragEnterOrOver;
        PreviewDragOver += OnNotchDragEnterOrOver;
        PreviewDragLeave += (_, _) =>
        {
            if (!_isDraggingFromShelf)
                DragDropHighlightBorder.Visibility = Visibility.Collapsed;
        };
        Drop += OnNotchDrop;

        ShelfAddBtn.Click += (_, _) => OpenFilePickerForShelf();
        ShelfEmptyDropZone.MouseLeftButtonUp += (_, _) => OpenFilePickerForShelf();
        ShelfClearBtn.Click += (_, _) =>
        {
            _settings.ShelfFiles.Clear();
            _settings.Save();
            RenderShelfPage();
        };

        ShelfDragAllBtn.PreviewMouseLeftButtonDown += (_, e) => _shelfDragStartPt = e.GetPosition(this);
        ShelfDragAllBtn.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            var diff = e.GetPosition(this) - _shelfDragStartPt;
            if (Math.Abs(diff.X) > 4 || Math.Abs(diff.Y) > 4)
            {
                var validFiles = _settings.ShelfFiles.Where(FileShelfService.Exists).ToArray();
                if (validFiles.Length > 0)
                {
                    StartShelfDragOut(ShelfDragAllBtn, validFiles);
                }
            }
        };
    }

    private void OnNotchDragEnterOrOver(object sender, DragEventArgs e)
    {
        if (_isDraggingFromShelf)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DragDropHighlightBorder.Visibility = Visibility.Visible;

            if (!_expanded)
            {
                _wantExpanded = true;
                _expanded = true;
                SwitchTab("Shelf");
                ApplyShape();
            }
            else if (_activeTab != "Shelf")
            {
                SwitchTab("Shelf");
            }
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnNotchDrop(object sender, DragEventArgs e)
    {
        DragDropHighlightBorder.Visibility = Visibility.Collapsed;
        if (_isDraggingFromShelf) return;

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            AddFilesToShelf(files);
            if (_activeTab != "Shelf")
                SwitchTab("Shelf");
            else
                RenderShelfPage();
        }
        e.Handled = true;
    }

    private void OpenFilePickerForShelf()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Pilih File untuk Disimpan ke Shelf",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true && dlg.FileNames.Length > 0)
        {
            AddFilesToShelf(dlg.FileNames);
            RenderShelfPage();
        }
    }

    private void AddFilesToShelf(IEnumerable<string> paths)
    {
        bool changed = false;
        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw) || !FileShelfService.Exists(raw)) continue;
            _settings.ShelfFiles.RemoveAll(p => string.Equals(p, raw, StringComparison.OrdinalIgnoreCase));
            _settings.ShelfFiles.Insert(0, raw);
            changed = true;
        }

        if (_settings.ShelfFiles.Count > 40)
            _settings.ShelfFiles.RemoveRange(40, _settings.ShelfFiles.Count - 40);

        if (changed)
        {
            _settings.Save();
            UpdateTabHighlight();
        }
    }

    private void StartShelfDragOut(DependencyObject source, string[] filePaths)
    {
        if (filePaths.Length == 0) return;
        try
        {
            _isDraggingFromShelf = true;
            DragDropHighlightBorder.Visibility = Visibility.Collapsed;
            var data = new DataObject(DataFormats.FileDrop, filePaths);
            DragDrop.DoDragDrop(source, data, DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch { }
        finally
        {
            _isDraggingFromShelf = false;
        }
    }

    private void RenderShelfPage()
    {
        int removed = _settings.ShelfFiles.RemoveAll(p => !FileShelfService.Exists(p));
        if (removed > 0) _settings.Save();

        UpdateTabHighlight();
        ShelfTiles.Children.Clear();

        int count = _settings.ShelfFiles.Count;
        ShelfCountText.Text = count > 0
            ? $"{count} file tersimpan · tahan dan seret keluar"
            : "Shelf kosong";

        ShelfDragAllBtn.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ShelfClearBtn.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfEmptyDropZone.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfScrollViewer.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (count == 0) return;

        var iconFont = (FontFamily)FindResource("Icons");

        foreach (string path in _settings.ShelfFiles.ToList())
        {
            var tile = new Border
            {
                Width = 246,
                Background = Theme.CardBg,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 7, 8, 7),
                Margin = new Thickness(0, 0, 6, 6),
                Cursor = Cursors.Hand,
                ToolTip = $"{FileShelfService.GetDisplayName(path)}\nKlik dua kali untuk membuka · Seret keluar untuk memindahkan"
            };

            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconSrc = FileShelfService.GetFileIcon(path);
            UIElement iconEl;
            if (iconSrc != null)
            {
                iconEl = new Image
                {
                    Source = iconSrc,
                    Width = 20,
                    Height = 20,
                    Margin = new Thickness(0, 0, 9, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                iconEl = new Border
                {
                    Width = 24,
                    Height = 24,
                    CornerRadius = new CornerRadius(6),
                    Background = Theme.Selected,
                    Margin = new Thickness(0, 0, 9, 0),
                    Child = new TextBlock
                    {
                        Text = FileShelfService.IsDirectory(path) ? "\uE8B7" : "\uE8A5",
                        FontFamily = iconFont,
                        FontSize = 11,
                        Foreground = Theme.Mist,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
            }
            Grid.SetColumn(iconEl, 0);
            g.Children.Add(iconEl);

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = FileShelfService.GetDisplayName(path),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Ink,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            textStack.Children.Add(new TextBlock
            {
                Text = FileShelfService.GetMetaLabel(path),
                FontSize = 10,
                Foreground = Theme.Faint,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(textStack, 1);
            g.Children.Add(textStack);

            var revealBtn = new Button
            {
                Style = (Style)FindResource("GhostIcon"),
                Width = 22,
                Height = 22,
                FontSize = 10,
                Content = "\uE8DA",
                ToolTip = "Tampilkan di Explorer"
            };
            revealBtn.Click += (_, e) =>
            {
                e.Handled = true;
                FileShelfService.RevealInExplorer(path);
            };
            Grid.SetColumn(revealBtn, 2);
            g.Children.Add(revealBtn);

            var delBtn = new Button
            {
                Style = (Style)FindResource("GhostIcon"),
                Width = 22,
                Height = 22,
                FontSize = 9,
                Content = "\uE711",
                ToolTip = "Hapus dari Shelf"
            };
            delBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _settings.ShelfFiles.Remove(path);
                _settings.Save();
                RenderShelfPage();
            };
            Grid.SetColumn(delBtn, 3);
            g.Children.Add(delBtn);

            tile.Child = g;
            tile.MouseEnter += (_, _) => tile.Background = Theme.CardHover;
            tile.MouseLeave += (_, _) => tile.Background = Theme.CardBg;

            Point downPt = default;
            bool isDown = false;
            tile.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2)
                {
                    isDown = false;
                    FileShelfService.OpenFileOrFolder(path);
                    e.Handled = true;
                    return;
                }
                downPt = e.GetPosition(this);
                isDown = true;
            };
            tile.MouseLeftButtonUp += (_, _) => isDown = false;
            tile.MouseMove += (_, e) =>
            {
                if (!isDown || e.LeftButton != MouseButtonState.Pressed) return;
                var diff = e.GetPosition(this) - downPt;
                if (Math.Abs(diff.X) > 4 || Math.Abs(diff.Y) > 4)
                {
                    isDown = false;
                    StartShelfDragOut(tile, new[] { path });
                }
            };

            ShelfTiles.Children.Add(tile);
        }
    }

    // ================= Halaman Pengaturan & Kustomisasi =================

    private void SetupSettingsPageEvents()
    {
        MonitorCycleBtn.Click += (_, _) =>
        {
            var screens = Forms.Screen.AllScreens;
            _settings.MonitorIndex = screens.Length <= 1 ? 0 : (_settings.MonitorIndex + 1) % screens.Length;
            _settings.Save();
            PositionWindow();
            RenderSettingsPage();
        };

        OffsetLeftBtn.Click += (_, _) =>
        {
            _settings.HorizontalOffset = Math.Clamp(_settings.HorizontalOffset - 40, -320, 320);
            _settings.Save();
            PositionWindow();
            RenderSettingsPage();
        };
        OffsetResetBtn.Click += (_, _) =>
        {
            _settings.HorizontalOffset = 0;
            _settings.Save();
            PositionWindow();
            RenderSettingsPage();
        };
        OffsetRightBtn.Click += (_, _) =>
        {
            _settings.HorizontalOffset = Math.Clamp(_settings.HorizontalOffset + 40, -320, 320);
            _settings.Save();
            PositionWindow();
            RenderSettingsPage();
        };

        SwFloat.Click += (_, _) => { if (!_updatingSettingsUi) SetFloatingStyle(SwFloat.IsChecked == true); };
        SwGlass.Click += (_, _) => { if (!_updatingSettingsUi) SetGlassStyle(SwGlass.IsChecked == true); };
        SwScrollVol.Click += (_, _) => { if (!_updatingSettingsUi) SetScrollVolumeEnabled(SwScrollVol.IsChecked == true); };
        SwPrayerAlerts.Click += (_, _) => { if (!_updatingSettingsUi) SetPrayerAlertsEnabled(SwPrayerAlerts.IsChecked == true); };
        SwSmartAlerts.Click += (_, _) => { if (!_updatingSettingsUi) SetPrayerAndBatteryAlertsEnabled(SwSmartAlerts.IsChecked == true); };
        TestSoundBtn.Click += (_, _) =>
        {
            var kind = (_testChimeCycle++ % 3) switch
            {
                0 => ChimeKind.Alert,
                1 => ChimeKind.Prayer,
                _ => ChimeKind.Gentle
            };
            SoundEffectsService.Play(kind);
            TestSoundBtn.Content = kind switch
            {
                ChimeKind.Alert => " ♪ Alert ",
                ChimeKind.Prayer => " ♪ Sholat ",
                _ => " ♪ Lembut "
            };
        };
    }

    private void RenderSettingsPage()
    {
        _updatingSettingsUi = true;
        try
        {
            // 1. Swatch warna bulat untuk Tema
            ThemeSwatches.Children.Clear();
            foreach (var preset in Theme.Presets)
            {
                bool active = string.Equals(preset.Key, _settings.ThemePreset, StringComparison.OrdinalIgnoreCase);
                var swatch = new Border
                {
                    Width = 16,
                    Height = 16,
                    CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(Theme.Hex(preset.AccentHex)),
                    BorderBrush = active ? Brushes.White : new SolidColorBrush(Theme.Hex("#33FFFFFF")),
                    BorderThickness = new Thickness(active ? 2 : 1),
                    Margin = new Thickness(5, 0, 0, 0),
                    Cursor = Cursors.Hand,
                    ToolTip = preset.Name
                };
                string key = preset.Key;
                swatch.MouseLeftButtonUp += (_, _) => SetThemePreset(key);
                ThemeSwatches.Children.Add(swatch);
            }

            // 2. Segmented control Ukuran (Scale)
            var scaleRow = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var (sc, label) in ScaleChoices)
            {
                bool active = Math.Abs(sc - _settings.NotchScale) < 0.04;
                var btn = new Button
                {
                    Style = (Style)FindResource("SegButton"),
                    Content = label,
                    Background = active ? Theme.Selected : Brushes.Transparent,
                    Foreground = active ? Theme.Ink : Theme.Mist
                };
                double captured = sc;
                btn.Click += (_, _) =>
                {
                    _settings.NotchScale = captured;
                    _settings.Save();
                    ApplyNotchScale(animate: true);
                    RenderSettingsPage();
                };
                scaleRow.Children.Add(btn);
            }
            ScaleSegHost.Child = new Border
            {
                Background = Theme.CardBg,
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(1.5),
                Child = scaleRow
            };

            // 3. Posisi & Monitor
            OffsetResetBtn.Content = _settings.HorizontalOffset == 0
                ? "Tengah"
                : (_settings.HorizontalOffset > 0 ? $"+{_settings.HorizontalOffset}" : $"{_settings.HorizontalOffset}");

            int screenCount = Math.Max(1, Forms.Screen.AllScreens.Length);
            int monIdx = Math.Clamp(_settings.MonitorIndex, 0, screenCount - 1);
            MonitorCycleBtn.Content = screenCount > 1 ? $"Layar {monIdx + 1} / {screenCount}" : "Utama";

            // 4. Segmented control Cincin Status
            var ringRow = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var (mode, label) in RingChoices)
            {
                bool active = string.Equals(mode, _settings.StatusRingMode, StringComparison.OrdinalIgnoreCase);
                var btn = new Button
                {
                    Style = (Style)FindResource("SegButton"),
                    Content = label,
                    Background = active ? Theme.Selected : Brushes.Transparent,
                    Foreground = active ? Theme.Ink : Theme.Mist
                };
                string captured = mode;
                btn.Click += (_, _) => SetStatusRingMode(captured);
                ringRow.Children.Add(btn);
            }
            RingSegHost.Child = new Border
            {
                Background = Theme.CardBg,
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(1.5),
                Child = ringRow
            };

            // 5. Switch toggles
            SwFloat.IsChecked = _settings.FloatingStyle;
            SwGlass.IsChecked = _settings.GlassStyle;
            SwScrollVol.IsChecked = _settings.ScrollVolumeEnabled;
            SwPrayerAlerts.IsChecked = _settings.PrayerAlertsEnabled;
            SwSmartAlerts.IsChecked = _settings.PrayerAndBatteryAlertsEnabled;
        }
        finally
        {
            _updatingSettingsUi = false;
        }
    }

    // ================= Visual Styles =================

    public void SetAutoHidePanel(bool enabled)
    {
        _settings.AutoHidePanel = enabled;
        _settings.Save();
        ApplyVisualStyle();
        ApplyShape(force: true);
    }

    public void SetFloatingStyle(bool enabled)
    {
        _settings.FloatingStyle = enabled;
        _settings.Save();
        ApplyVisualStyle();
        RenderSettingsPage();
        ApplyShape(force: true);
    }

    public void SetGlassStyle(bool enabled)
    {
        _settings.GlassStyle = enabled;
        _settings.Save();
        ApplyVisualStyle();
        RenderSettingsPage();
    }

    public void SetStatusRingMode(string mode)
    {
        _settings.StatusRingMode = mode;
        _settings.Save();
        UpdateStatusRing();
        RenderSettingsPage();
    }

    private void ApplyCornerRadius(double r)
    {
        r = Math.Max(0, r);
        var cr = _settings.FloatingStyle ? new CornerRadius(r) : new CornerRadius(0, 0, r, r);
        Notch.CornerRadius = cr;
        InnerRimBorder.CornerRadius = cr;
        DragDropHighlightBorder.CornerRadius = cr;
        BottomGlowBorder.CornerRadius = cr;
        GlassBackdropBrushHost.CornerRadius = cr;
        GlassTintBorder.CornerRadius = cr;
        GlassSheenBorder.CornerRadius = cr;
        FloatShadow.CornerRadius = cr;
    }

    private void ApplyVisualStyle()
    {
        bool floating = _settings.FloatingStyle;
        bool glass = _settings.GlassStyle;
        bool autoHide = _settings.AutoHidePanel;

        NotchRow.Margin = floating ? new Thickness(0, 10, 0, 0) : new Thickness(0);
        // Saat mode kaca aktif, sembunyikan kuping hitam solid di kiri-kanan agar kaca terlihat utuh & bening seperti Apple
        EarL.Visibility = (floating || glass) ? Visibility.Collapsed : Visibility.Visible;
        EarR.Visibility = (floating || glass) ? Visibility.Collapsed : Visibility.Visible;
        FloatShadow.Visibility = (floating || glass) ? Visibility.Visible : Visibility.Collapsed;

        InnerRimBorder.BorderThickness = floating ? new Thickness(1) : new Thickness(1, 0, 1, 1);
        GlassTintBorder.Background = Theme.NotchGlassTint;

        if (glass)
        {
            Notch.Background = new SolidColorBrush(Color.FromArgb(0x05, 0xFF, 0xFF, 0xFF));
            InnerRimBorder.BorderBrush = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(Theme.Hex("#58FFFFFF"), 0.0),
                    new GradientStop(Theme.Hex("#26FFFFFF"), 0.5),
                    new GradientStop(Theme.Hex("#42FFFFFF"), 1.0),
                }, new Point(0, 0), new Point(0, 1));
            GlassBackdropLayer.Visibility = Visibility.Visible;
            _lastGlassBackdropHash = 0;
            CaptureGlassBackdrop(forceDuringAnim: true);
            if (!_backdropTimer.IsEnabled) _backdropTimer.Start();
        }
        else
        {
            _backdropTimer.Stop();
            NotchInnerClip.Clip = null;
            Notch.Background = Theme.NotchSolid;
            EarL.Fill = Brushes.Black;
            EarR.Fill = Brushes.Black;
            InnerRimBorder.BorderBrush = new SolidColorBrush(Theme.Hex("#14FFFFFF"));
            GlassBackdropLayer.Visibility = Visibility.Collapsed;
        }

        CollapseBtn.Foreground = autoHide ? Theme.Accent : Theme.Mist;
        ApplyCornerRadius(Radius);
    }

    private void CaptureGlassBackdrop(bool forceDuringAnim = false)
    {
        if (!_settings.GlassStyle || !IsLoaded) return;

        // Jangan lakukan screen capture berkala saat animasi hover buka/tutup sedang berjalan agar frame rate 120 FPS murni tanpa stutter
        if (!forceDuringAnim && DateTime.Now < _animatingUntil) return;

        double curW = Notch.ActualWidth > 0 ? Notch.ActualWidth : Notch.Width;
        double curH = Notch.ActualHeight > 0 ? Notch.ActualHeight : Notch.Height;
        double wDip = forceDuringAnim && _targetW > 0 ? Math.Max(curW, _targetW) : curW;
        double hDip = forceDuringAnim && _targetH > 0 ? Math.Max(curH, _targetH) : curH;
        if (double.IsNaN(wDip) || double.IsNaN(hDip) || hDip <= 2 || wDip <= 4) return;

        // Hitung koordinat layar berdasarkan pusat horizontal window agar akurat meski ukuran sedang bertransisi
        double scale = Math.Clamp(_settings.NotchScale, 0.85, 1.30);
        double topMarginDip = _settings.FloatingStyle ? 10.0 : 0.0;
        double leftDip = Left + (Width - wDip * scale) / 2.0;
        double topDip = Top + topMarginDip * scale;

        int screenX = (int)Math.Round(leftDip * _cachedDpiX);
        int screenY = (int)Math.Round(topDip * _cachedDpiY);
        int pxW = (int)Math.Round(wDip * scale * _cachedDpiX);
        int pxH = (int)Math.Round(hDip * scale * _cachedDpiY);
        ulong prevHash = forceDuringAnim ? 0UL : _lastGlassBackdropHash;

        if (Interlocked.CompareExchange(ref _glassCaptureInFlight, 1, 0) != 0)
            return;

        Task.Run(() =>
        {
            bool handedToUi = false;
            try
            {
                if (!Native.TryCaptureBackdropPixels(screenX, screenY, pxW, pxH, prevHash, out byte[]? buf, out int smallW, out int smallH, out ulong newHash) ||
                    buf == null || smallW <= 0 || smallH <= 0)
                {
                    return;
                }

                _lastGlassBackdropHash = newHash;
                handedToUi = true;

                Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
                {
                    try
                    {
                        if (!_settings.GlassStyle) return;
                        if (_glassWriteableBmp == null || _glassWriteableBmp.PixelWidth != smallW || _glassWriteableBmp.PixelHeight != smallH)
                        {
                            _glassWriteableBmp = new WriteableBitmap(smallW, smallH, 96, 96, PixelFormats.Pbgra32, null);
                            GlassBackdropBrush.ImageSource = _glassWriteableBmp;
                        }
                        _glassWriteableBmp.WritePixels(new Int32Rect(0, 0, smallW, smallH), buf, smallW * 4, 0);
                    }
                    catch { }
                    finally
                    {
                        Interlocked.Exchange(ref _glassCaptureInFlight, 0);
                    }
                });
            }
            catch { }
            finally
            {
                if (!handedToUi)
                {
                    Interlocked.Exchange(ref _glassCaptureInFlight, 0);
                }
            }
        });
    }

    private void UpdateStatusRing()
    {
        string mode = _settings.StatusRingMode;
        if (mode == "None")
        {
            StatusRingHost.Visibility = Visibility.Collapsed;
            return;
        }

        StatusRingHost.Visibility = Visibility.Visible;
        double ratio;
        Brush ringBrush;
        string label;

        if (mode == "Water")
        {
            ratio = _settings.WaterGoalMl > 0
                ? Math.Clamp((double)_settings.WaterTodayMl / _settings.WaterGoalMl, 0, 1)
                : 0;
            ringBrush = Theme.Accent;
            label = $"{(int)Math.Round(ratio * 100)}";
            StatusRingHost.ToolTip = $"Minum hari ini: {_settings.WaterTodayMl} / {_settings.WaterGoalMl} ml";
        }
        else
        {
            var (pct, charging) = SystemInfoService.GetBatteryInfo();
            ratio = Math.Clamp(pct / 100.0, 0, 1);
            ringBrush = charging ? Theme.Green : (pct <= 20 ? Theme.Red : Theme.Accent);
            label = $"{pct}";
            StatusRingHost.ToolTip = $"Baterai {pct}%" + (charging ? " · Mengisi daya" : "");
        }

        StatusRingText.Text = label;
        StatusRingArc.Stroke = ringBrush;
        StatusRingArc.Data = BuildArcGeometry(10, 10, 7.5, ratio);
    }

    private static Geometry BuildArcGeometry(double cx, double cy, double r, double ratio)
    {
        ratio = Math.Clamp(ratio, 0.01, 0.999);
        double angle = ratio * 360.0;
        double rad = (angle - 90.0) * Math.PI / 180.0;
        var start = new Point(cx, cy - r);
        var end = new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
        bool largeArc = angle > 180.0;

        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, largeArc, SweepDirection.Clockwise, true));
        var geom = new PathGeometry();
        geom.Figures.Add(fig);
        return geom;
    }

    // ================= Navigasi Tab =================

    public void SwitchTab(string tab)
    {
        if (tab != "Settings" && Array.IndexOf(TabOrder, tab) < 0) tab = "Music";
        _activeTab = tab;
        if (tab != "Settings" && _settings.LastTab != tab)
        {
            _settings.LastTab = tab;
            _settings.Save();
        }

        PageMusic.Visibility = tab == "Music" ? Visibility.Visible : Visibility.Collapsed;
        PageWidgets.Visibility = tab == "Widgets" ? Visibility.Visible : Visibility.Collapsed;
        PageTodo.Visibility = tab == "Todo" ? Visibility.Visible : Visibility.Collapsed;
        PageClipboard.Visibility = tab == "Clipboard" ? Visibility.Visible : Visibility.Collapsed;
        PageShelf.Visibility = tab == "Shelf" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = tab == "Settings" ? Visibility.Visible : Visibility.Collapsed;

        UpdateTabHighlight();
        if (tab == "Widgets") RenderWidgets();
        else if (tab == "Todo") RenderTodoCalendar();
        else if (tab == "Clipboard") RenderClipboardPage();
        else if (tab == "Shelf") RenderShelfPage();
        else if (tab == "Settings") RenderSettingsPage();
        else UpdateIdleDashboard();

        ApplyShape();
    }

    private void UpdateTabHighlight()
    {
        Button[] tabs = { TabMusicBtn, TabWidgetsBtn, TabTodoBtn, TabClipBtn, TabShelfBtn };
        int activeIdx = Array.IndexOf(TabOrder, _activeTab);

        if (activeIdx >= 0)
        {
            TabIndicator.Visibility = Visibility.Visible;
            var anim = new DoubleAnimation(activeIdx * 34.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            TabIndicatorShift.BeginAnimation(TranslateTransform.XProperty, anim);
        }
        else
        {
            TabIndicator.Visibility = Visibility.Collapsed;
        }

        for (int i = 0; i < tabs.Length; i++)
        {
            tabs[i].Foreground = (i == activeIdx) ? Theme.Ink : Theme.Faint;
        }

        SettingsBtn.Foreground = _activeTab == "Settings" ? Theme.Ink : Theme.Mist;
        SettingsBtn.Background = _activeTab == "Settings" ? Theme.Selected : Brushes.Transparent;

        TabShelfBadge.Visibility = _settings.ShelfFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TabTodoBadge.Visibility = CountOverdueTodos(DateTime.Now) > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateIdleDashboard()
    {
        var now = DateTime.Now;
        IdlePrayerRow.Visibility = _settings.PrayerAlertsEnabled ? Visibility.Visible : Visibility.Collapsed;
        var (nextPrayer, _) = SystemInfoService.GetNextPrayer(now, _settings.PrayerCity);
        IdleSummaryPrayer.Text = $"{nextPrayer.Name} {nextPrayer.Time:hh\\:mm}";

        string todayStr = now.ToString("yyyy-MM-dd");
        int totalTodo = _settings.Todos.Count(t => t.Date == todayStr);
        int doneTodo = _settings.Todos.Count(t => t.Date == todayStr && t.IsDone);
        int overdueCount = CountOverdueTodos(now);
        if (overdueCount > 0)
        {
            IdleSummaryTodo.Text = $"{overdueCount} jatuh tempo";
            IdleSummaryTodo.Foreground = Theme.Red;
        }
        else
        {
            IdleSummaryTodo.Text = totalTodo > 0 ? $"{doneTodo}/{totalTodo} selesai" : "Kosong";
            IdleSummaryTodo.Foreground = Theme.Ink;
        }

        IdleSummaryWater.Text = $"{_settings.WaterTodayMl} / {_settings.WaterGoalMl} ml";
    }

    // ================= Halaman 2: Widgets =================

    private void OpenWidgetPickerMenu(int slot, Button anchor)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("DarkMenu") };
        string cur = slot == 1 ? _settings.WidgetSlot1 : _settings.WidgetSlot2;
        foreach (var (key, label) in WidgetCatalog)
        {
            var item = new MenuItem
            {
                Header = label,
                IsChecked = key == cur,
            };
            string captured = key;
            item.Click += (_, _) =>
            {
                if (slot == 1) _settings.WidgetSlot1 = captured;
                else _settings.WidgetSlot2 = captured;
                _settings.Save();
                RenderWidgets();
            };
            menu.Items.Add(item);
        }
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void CycleWidget(int slot)
    {
        string cur = slot == 1 ? _settings.WidgetSlot1 : _settings.WidgetSlot2;
        int idx = Array.FindIndex(WidgetCatalog, w => w.Key == cur);
        string next = WidgetCatalog[(idx + 1) % WidgetCatalog.Length].Key;
        if (slot == 1) _settings.WidgetSlot1 = next;
        else _settings.WidgetSlot2 = next;
        _settings.Save();
        RenderWidgets();
    }

    private void RenderWidgets()
    {
        Widget1PickText.Text = GetWidgetHeader(_settings.WidgetSlot1);
        Widget2PickText.Text = GetWidgetHeader(_settings.WidgetSlot2);
        Widget1Host.Content = BuildWidgetContent(_settings.WidgetSlot1);
        Widget2Host.Content = BuildWidgetContent(_settings.WidgetSlot2);
    }

    private static string GetWidgetHeader(string type)
    {
        foreach (var (k, label) in WidgetCatalog)
            if (k == type) return label;
        return "Widget";
    }

    private UIElement BuildWidgetContent(string type)
    {
        var now = DateTime.Now;
        var mist = Theme.Mist;
        var ink = Theme.Ink;
        var faint = Theme.Faint;
        var displayFont = (FontFamily)FindResource("Display");

        switch (type)
        {
            case "Week":
            {
                var sp = new StackPanel();
                var grid = new UniformGrid { Columns = 7, Margin = new Thickness(0, 2, 0, 8) };
                int diff = ((int)now.DayOfWeek + 6) % 7;
                var monday = now.Date.AddDays(-diff);
                string[] dayNames = { "S", "S", "R", "K", "J", "S", "M" };

                for (int i = 0; i < 7; i++)
                {
                    var d = monday.AddDays(i);
                    bool isToday = d.Date == now.Date;
                    var cell = new Border
                    {
                        Background = isToday ? Theme.Accent : Brushes.Transparent,
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(0, 3, 0, 3),
                        Margin = new Thickness(1, 0, 1, 0)
                    };
                    var inner = new StackPanel();
                    inner.Children.Add(new TextBlock
                    {
                        Text = dayNames[i],
                        FontSize = 9,
                        Foreground = isToday ? Theme.OnLight : faint,
                        HorizontalAlignment = HorizontalAlignment.Center
                    });
                    inner.Children.Add(new TextBlock
                    {
                        Text = d.Day.ToString(),
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = isToday ? Theme.OnLight : ink,
                        HorizontalAlignment = HorizontalAlignment.Center
                    });
                    cell.Child = inner;
                    grid.Children.Add(cell);
                }
                sp.Children.Add(grid);

                string todayStr = now.ToString("yyyy-MM-dd");
                int todayTotal = _settings.Todos.Count(t => t.Date == todayStr);
                int todayDone = _settings.Todos.Count(t => t.Date == todayStr && t.IsDone);
                var nextTask = _settings.Todos
                    .Where(t => t.Date == todayStr && !t.IsDone)
                    .OrderBy(t => t.Time)
                    .FirstOrDefault();

                bool nextOverdue = nextTask != null && GetTodoDueState(nextTask, now, out _) == TodoDueState.Overdue;

                sp.Children.Add(new TextBlock
                {
                    Text = todayTotal > 0 ? $"{todayDone} dari {todayTotal} selesai" : "Tidak ada agenda hari ini",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ink
                });
                sp.Children.Add(new TextBlock
                {
                    Text = nextTask != null
                        ? $"{nextTask.Time} · {nextTask.Title}"
                        : "Tambahkan jadwal di tab Agenda",
                    FontSize = 10.5,
                    Foreground = nextOverdue ? Theme.Red : mist,
                    Margin = new Thickness(0, 1, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                return sp;
            }

            case "Prayer":
            {
                var (next, rem) = SystemInfoService.GetNextPrayer(now, _settings.PrayerCity);
                var sp = new StackPanel();
                var topRow = new Grid();
                topRow.Children.Add(new TextBlock
                {
                    Text = $"{next.Name}  {next.Time:hh\\:mm}",
                    FontSize = 17,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ink
                });
                var cityBtn = new Button
                {
                    Style = (Style)FindResource("TextButton"),
                    Background = Brushes.Transparent,
                    Padding = new Thickness(6, 1, 6, 2),
                    Content = _settings.PrayerCity,
                    FontSize = 10.5,
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                cityBtn.Click += (_, _) =>
                {
                    int idx = Array.FindIndex(SystemInfoService.Cities, c => c.City == _settings.PrayerCity);
                    _settings.PrayerCity = SystemInfoService.Cities[(idx + 1) % SystemInfoService.Cities.Length].City;
                    _settings.Save();
                    RenderWidgets();
                };
                topRow.Children.Add(cityBtn);
                sp.Children.Add(topRow);

                sp.Children.Add(new TextBlock
                {
                    Text = $"{(int)rem.TotalHours}j {rem.Minutes}m lagi",
                    FontSize = 10.5,
                    Foreground = mist,
                    Margin = new Thickness(0, 1, 0, 7)
                });

                var all = SystemInfoService.GetPrayerTimes(now.Date, _settings.PrayerCity);
                var row = new UniformGrid { Columns = 5 };
                foreach (var p in all)
                {
                    var col = new StackPanel();
                    bool isNext = p.Name == next.Name;
                    col.Children.Add(new TextBlock
                    {
                        Text = p.Name[..Math.Min(3, p.Name.Length)],
                        FontSize = 9,
                        Foreground = isNext ? Theme.AccentSoft : faint,
                        HorizontalAlignment = HorizontalAlignment.Center
                    });
                    col.Children.Add(new TextBlock
                    {
                        Text = p.Time.ToString(@"hh\:mm"),
                        FontSize = 9.5,
                        FontWeight = isNext ? FontWeights.SemiBold : FontWeights.Normal,
                        Foreground = isNext ? ink : mist,
                        HorizontalAlignment = HorizontalAlignment.Center
                    });
                    row.Children.Add(col);
                }
                sp.Children.Add(row);
                return sp;
            }

            case "Water":
            {
                double liters = _settings.WaterTodayMl / 1000.0;
                double goalL = _settings.WaterGoalMl / 1000.0;
                double ratio = _settings.WaterGoalMl > 0
                    ? Math.Clamp((double)_settings.WaterTodayMl / _settings.WaterGoalMl, 0, 1) : 0;

                var sp = new StackPanel();
                var top = new Grid();
                top.Children.Add(new TextBlock
                {
                    Text = $"{liters:0.00} L",
                    FontSize = 20,
                    FontFamily = displayFont,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ink
                });
                top.Children.Add(new TextBlock
                {
                    Text = $"target {goalL:0.0} L",
                    FontSize = 10.5,
                    Foreground = faint,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 2)
                });
                sp.Children.Add(top);

                var barGrid = new Grid { Height = 4, Margin = new Thickness(0, 7, 0, 10) };
                barGrid.Children.Add(new Border { CornerRadius = new CornerRadius(2), Background = Theme.Track });
                barGrid.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(2),
                    Background = Theme.Accent,
                    RenderTransformOrigin = new Point(0, 0.5),
                    RenderTransform = new ScaleTransform(ratio, 1)
                });
                sp.Children.Add(barGrid);

                var btnRow = new StackPanel { Orientation = Orientation.Horizontal };
                var drinkBtn = new Button
                {
                    Style = (Style)FindResource("TextButton"),
                    Background = Theme.AccentTint,
                    Foreground = Theme.AccentSoft,
                    Content = $"+{_settings.WaterCupMl} ml",
                    Margin = new Thickness(0, 0, 6, 0)
                };
                drinkBtn.Click += (_, _) =>
                {
                    _settings.WaterTodayMl += _settings.WaterCupMl;
                    _settings.Save();
                    UpdateStatusRing();
                    RenderWidgets();
                };
                var resetBtn = new Button
                {
                    Style = (Style)FindResource("TextButton"),
                    Background = Brushes.Transparent,
                    Content = "Reset"
                };
                resetBtn.Click += (_, _) =>
                {
                    _settings.WaterTodayMl = 0;
                    _settings.Save();
                    UpdateStatusRing();
                    RenderWidgets();
                };
                btnRow.Children.Add(drinkBtn);
                btnRow.Children.Add(resetBtn);
                sp.Children.Add(btnRow);
                return sp;
            }

            case "Focus":
            {
                var ts = TimeSpan.FromSeconds(_pomoSecondsLeft);
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock
                {
                    Text = $"{ts.Minutes:00}:{ts.Seconds:00}",
                    FontSize = 22,
                    FontFamily = displayFont,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = _pomoRunning ? Theme.AccentSoft : ink
                });
                sp.Children.Add(new TextBlock
                {
                    Text = $"{_settings.FocusSessionsToday} sesi · {_settings.FocusMinutesToday} mnt hari ini",
                    FontSize = 10.5,
                    Foreground = mist,
                    Margin = new Thickness(0, 1, 0, 8)
                });

                var btnRow = new StackPanel { Orientation = Orientation.Horizontal };
                var startBtn = new Button
                {
                    Style = (Style)FindResource("TextButton"),
                    Background = _pomoRunning ? Theme.Selected : Theme.AccentTint,
                    Foreground = _pomoRunning ? ink : Theme.AccentSoft,
                    Content = _pomoRunning ? "Jeda" : "Mulai",
                    Margin = new Thickness(0, 0, 6, 0)
                };
                startBtn.Click += (_, _) =>
                {
                    _pomoRunning = !_pomoRunning;
                    _lastPomoTick = DateTime.Now;
                    RenderWidgets();
                };
                var rstBtn = new Button
                {
                    Style = (Style)FindResource("TextButton"),
                    Background = Brushes.Transparent,
                    Content = "Reset"
                };
                rstBtn.Click += (_, _) =>
                {
                    _pomoRunning = false;
                    _pomoSecondsLeft = 25 * 60;
                    RenderWidgets();
                };
                btnRow.Children.Add(startBtn);
                btnRow.Children.Add(rstBtn);
                sp.Children.Add(btnRow);
                return sp;
            }

            case "WorldClock":
            {
                (string City, double Offset)[] worldCities =
                {
                    ("Tokyo", 9), ("London", 0), ("New York", -4), ("Makkah", 3), ("Sydney", 10), ("Seoul", 9)
                };
                var worldNow = DateTime.UtcNow.AddHours(_settings.WorldClockOffsetHours);
                double diffH = _settings.WorldClockOffsetHours - TimeZoneInfo.Local.GetUtcOffset(now).TotalHours;
                string diffLabel = diffH >= 0 ? $"+{diffH:0.#}j" : $"{diffH:0.#}j";

                var sp = new StackPanel();
                var top = new Grid();
                top.Children.Add(new TextBlock
                {
                    Text = worldNow.ToString("HH:mm"),
                    FontSize = 23,
                    FontFamily = displayFont,
                    FontWeight = FontWeights.Light,
                    Foreground = ink
                });
                var switchCity = new Button
                {
                    Style = (Style)FindResource("TextButton"),
                    Background = Brushes.Transparent,
                    Padding = new Thickness(6, 2, 6, 2),
                    Content = _settings.WorldClockCity,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                switchCity.Click += (_, _) =>
                {
                    int idx = Array.FindIndex(worldCities, c => c.City == _settings.WorldClockCity);
                    var next = worldCities[(idx + 1) % worldCities.Length];
                    _settings.WorldClockCity = next.City;
                    _settings.WorldClockOffsetHours = next.Offset;
                    _settings.Save();
                    RenderWidgets();
                };
                top.Children.Add(switchCity);
                sp.Children.Add(top);

                sp.Children.Add(new TextBlock
                {
                    Text = $"{worldNow:ddd, d MMM} · {diffLabel} dari lokal",
                    FontSize = 10.5,
                    Foreground = mist,
                    Margin = new Thickness(0, 4, 0, 0)
                });
                return sp;
            }

            case "Battery":
            {
                var (pct, charging) = SystemInfoService.GetBatteryInfo();
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock
                {
                    Text = $"{pct}%",
                    FontSize = 23,
                    FontFamily = displayFont,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = charging ? Theme.Green : ink
                });
                sp.Children.Add(new TextBlock
                {
                    Text = charging ? "Mengisi daya" : "Daya baterai",
                    FontSize = 10.5,
                    Foreground = mist,
                    Margin = new Thickness(0, 1, 0, 8)
                });
                var g = new Grid { Height = 4 };
                g.Children.Add(new Border { CornerRadius = new CornerRadius(2), Background = Theme.Track });
                g.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(2),
                    Background = charging ? Theme.Green : Theme.Accent,
                    RenderTransformOrigin = new Point(0, 0.5),
                    RenderTransform = new ScaleTransform(Math.Clamp(pct / 100.0, 0, 1), 1)
                });
                sp.Children.Add(g);
                return sp;
            }

            case "Moon":
            {
                var (name, fraction, illum) = SystemInfoService.GetMoonPhase(now);
                var sp = new StackPanel();
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 8) };
                row.Children.Add(BuildMoonVisual(fraction));

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
                info.Children.Add(new TextBlock
                {
                    Text = name,
                    FontSize = 13.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ink
                });
                info.Children.Add(new TextBlock
                {
                    Text = $"Iluminasi {illum}%",
                    FontSize = 10.5,
                    Foreground = mist
                });
                row.Children.Add(info);
                sp.Children.Add(row);
                sp.Children.Add(new TextBlock
                {
                    Text = now.ToString("d MMMM yyyy", _id),
                    FontSize = 10.5,
                    Foreground = faint
                });
                return sp;
            }

            default:
            {
                DateTime.TryParse(_settings.CountdownDate, out var target);
                if (target == default) target = new DateTime(now.Year + 1, 1, 1);
                int daysLeft = Math.Max(0, (int)Math.Ceiling((target.Date - now.Date).TotalDays));

                var sp = new StackPanel();
                sp.Children.Add(new TextBlock
                {
                    Text = $"{daysLeft} hari",
                    FontSize = 22,
                    FontFamily = displayFont,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ink
                });
                sp.Children.Add(new TextBlock
                {
                    Text = _settings.CountdownTitle,
                    FontSize = 11.5,
                    Foreground = mist,
                    Margin = new Thickness(0, 1, 0, 2)
                });
                sp.Children.Add(new TextBlock
                {
                    Text = target.ToString("d MMMM yyyy", _id),
                    FontSize = 10.5,
                    Foreground = faint
                });
                return sp;
            }
        }
    }

    private static UIElement BuildMoonVisual(double fraction)
    {
        const double size = 32;
        var grid = new Grid { Width = size, Height = size };
        grid.Children.Add(new Ellipse
        {
            Width = size,
            Height = size,
            Fill = new SolidColorBrush(Theme.Hex("#16FFFFFF")),
        });
        double illumRatio = (1.0 - Math.Cos(fraction * 2 * Math.PI)) / 2.0;
        var lit = new Ellipse
        {
            Width = Math.Max(4, size * illumRatio),
            Height = size - 2,
            HorizontalAlignment = fraction <= 0.5 ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Margin = new Thickness(1),
            Fill = Theme.Ink
        };
        grid.Children.Add(lit);
        return grid;
    }

    // ================= Halaman 3: Agenda & Due Warning =================

    private enum TodoDueState
    {
        Normal,
        DueSoon,
        Overdue
    }

    private static string NormalizeTimeInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "09:00";
        string s = raw.Trim().Replace('.', ':');
        var parts = s.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && int.TryParse(parts[0], out int onlyHour))
        {
            if (parts[0].Length == 4)
            {
                int hh = Math.Clamp(onlyHour / 100, 0, 23);
                int mm = Math.Clamp(onlyHour % 100, 0, 59);
                return $"{hh:00}:{mm:00}";
            }
            return $"{Math.Clamp(onlyHour, 0, 23):00}:00";
        }
        if (parts.Length >= 2 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m))
        {
            h = Math.Clamp(h, 0, 23);
            m = Math.Clamp(m, 0, 59);
            return $"{h:00}:{m:00}";
        }
        return "09:00";
    }

    private static bool TryGetTodoDueDateTime(string dateStr, string timeStr, out DateTime dueAt)
    {
        dueAt = default;
        if (!DateTime.TryParseExact(dateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var datePart))
            return false;

        string normTime = NormalizeTimeInput(timeStr);
        var parts = normTime.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m))
        {
            dueAt = datePart.Date.AddHours(h).AddMinutes(m);
            return true;
        }
        dueAt = datePart.Date.AddHours(9);
        return true;
    }

    private static TodoDueState GetTodoDueState(TodoItem item, DateTime now, out TimeSpan remaining)
    {
        remaining = TimeSpan.Zero;
        if (item.IsDone || !TryGetTodoDueDateTime(item.Date, item.Time, out var dueAt))
            return TodoDueState.Normal;

        remaining = dueAt - now;
        if (now >= dueAt)
            return TodoDueState.Overdue;
        if (remaining.TotalMinutes <= 15.0)
            return TodoDueState.DueSoon;
        return TodoDueState.Normal;
    }

    private int CountOverdueTodos(DateTime now)
    {
        int count = 0;
        foreach (var t in _settings.Todos)
        {
            if (!t.IsDone && GetTodoDueState(t, now, out _) == TodoDueState.Overdue)
                count++;
        }
        return count;
    }

    private void PlayAlertSound(ChimeKind kind)
    {
        if (!_settings.AlertSoundEnabled) return;
        SoundEffectsService.Play(kind);
    }

    private void CheckTodoDueWarnings(DateTime now)
    {
        bool anyNewlyAlerted = false;
        foreach (var item in _settings.Todos)
        {
            if (item.IsDone) continue;
            var state = GetTodoDueState(item, now, out var rem);
            if (state == TodoDueState.Overdue && _notifiedDueTodoIds.Add(item.Id))
            {
                _notifiedSoonTodoIds.Add(item.Id);
                anyNewlyAlerted = true;
                _compactDueAlertText = $"Jatuh tempo · {item.Title} ({item.Time})";
                _compactDueAlertUntil = now.AddSeconds(16);
                _customTodoWarning = $"Jatuh tempo: \"{item.Title}\" ({item.Time})";
                _warningDismissedForCurrentSelection = false;

                PlayAlertSound(ChimeKind.Alert);
            }
            else if (state == TodoDueState.DueSoon && _notifiedSoonTodoIds.Add(item.Id))
            {
                int mins = Math.Max(1, (int)Math.Ceiling(rem.TotalMinutes));
                anyNewlyAlerted = true;
                _compactSmartAlertText = $"{mins} mnt lagi · {item.Title} ({item.Time})";
                _compactSmartAlertBrush = Theme.Amber;
                _compactSmartAlertUntil = now.AddSeconds(12);
                _customTodoWarning = $"Segera ({mins} mnt lagi): \"{item.Title}\" ({item.Time})";
                _warningDismissedForCurrentSelection = false;

                PlayAlertSound(ChimeKind.Gentle);
            }
        }

        if (anyNewlyAlerted)
        {
            UpdateTabHighlight();
            if (_activeTab == "Todo") RenderTodoCalendar();
            else if (_activeTab == "Widgets") RenderWidgets();
            ApplyShape();
        }
        else if (_activeTab == "Todo")
        {
            UpdateTodoWarningBanner();
        }
    }

    private void UpdateTodoWarningBanner()
    {
        var now = DateTime.Now;

        if (TryGetTodoDueDateTime(_selectedTodoDate, TodoTimeInput.Text, out var inputDueAt))
        {
            var inputRem = inputDueAt - now;
            if (now >= inputDueAt)
            {
                TodoTimeBorder.BorderBrush = Theme.DueBorder;
                TodoTimeInput.Foreground = Theme.Red;
            }
            else if (inputRem.TotalMinutes <= 15.0)
            {
                TodoTimeBorder.BorderBrush = Theme.SoonBorder;
                TodoTimeInput.Foreground = Theme.Amber;
            }
            else
            {
                TodoTimeBorder.BorderBrush = Brushes.Transparent;
                TodoTimeInput.Foreground = Theme.Mist;
            }
        }

        if (!string.IsNullOrWhiteSpace(_customTodoWarning))
        {
            TodoWarningBanner.Background = Theme.DueBg;
            TodoWarningText.Foreground = Theme.Red;
            TodoWarningText.Text = _customTodoWarning;
            TodoWarningBanner.Visibility = Visibility.Visible;
            return;
        }

        if (_warningDismissedForCurrentSelection)
        {
            TodoWarningBanner.Visibility = Visibility.Collapsed;
            return;
        }

        if (!string.IsNullOrWhiteSpace(TodoTitleInput.Text) &&
            TryGetTodoDueDateTime(_selectedTodoDate, TodoTimeInput.Text, out var typedDueAt))
        {
            if (now >= typedDueAt)
            {
                string norm = NormalizeTimeInput(TodoTimeInput.Text);
                TodoWarningBanner.Background = Theme.DueBg;
                TodoWarningText.Foreground = Theme.Red;
                TodoWarningText.Text = $"Jam {norm} sudah lewat — agenda akan ditandai jatuh tempo.";
                TodoWarningBanner.Visibility = Visibility.Visible;
                return;
            }
            if ((typedDueAt - now).TotalMinutes <= 15.0)
            {
                int mins = Math.Max(1, (int)Math.Ceiling((typedDueAt - now).TotalMinutes));
                TodoWarningBanner.Background = Theme.SoonBg;
                TodoWarningText.Foreground = Theme.Amber;
                TodoWarningText.Text = $"Kurang dari {mins} menit lagi.";
                TodoWarningBanner.Visibility = Visibility.Visible;
                return;
            }
        }

        var overdueOnDate = _settings.Todos
            .Where(t => t.Date == _selectedTodoDate && !t.IsDone && GetTodoDueState(t, now, out _) == TodoDueState.Overdue)
            .OrderBy(t => t.Time)
            .ToList();

        if (overdueOnDate.Count > 0)
        {
            var first = overdueOnDate[0];
            TodoWarningBanner.Background = Theme.DueBg;
            TodoWarningText.Foreground = Theme.Red;
            TodoWarningText.Text = overdueOnDate.Count == 1
                ? $"Jatuh tempo: {first.Title} ({first.Time})"
                : $"{overdueOnDate.Count} agenda melewati jatuh tempo · {first.Title} ({first.Time})";
            TodoWarningBanner.Visibility = Visibility.Visible;
            return;
        }

        TodoWarningBanner.Visibility = Visibility.Collapsed;
    }

    private void RenderTodoCalendar()
    {
        WeekStripGrid.Children.Clear();
        var now = DateTime.Now;
        int diff = ((int)now.DayOfWeek + 6) % 7;
        var monday = now.Date.AddDays(-diff);
        string[] dayNames = { "Sen", "Sel", "Rab", "Kam", "Jum", "Sab", "Min" };

        for (int i = 0; i < 7; i++)
        {
            var d = monday.AddDays(i);
            string dateKey = d.ToString("yyyy-MM-dd");
            bool isSelected = dateKey == _selectedTodoDate;
            int count = _settings.Todos.Count(t => t.Date == dateKey && !t.IsDone);
            int overdueDayCount = _settings.Todos.Count(t => t.Date == dateKey && !t.IsDone && GetTodoDueState(t, now, out _) == TodoDueState.Overdue);

            var btn = new Border
            {
                Background = isSelected ? Theme.Selected : Theme.CardBg,
                CornerRadius = new CornerRadius(8),
                Margin = new Thickness(2, 0, 2, 0),
                Padding = new Thickness(0, 3, 0, 3),
                Cursor = Cursors.Hand
            };
            var st = new StackPanel();
            st.Children.Add(new TextBlock
            {
                Text = dayNames[i],
                FontSize = 9,
                Foreground = isSelected ? Theme.Ink : (overdueDayCount > 0 ? Theme.Red : Theme.Faint),
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var dayRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            dayRow.Children.Add(new TextBlock
            {
                Text = d.Day.ToString(),
                FontSize = 11,
                FontWeight = isSelected ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = isSelected ? Theme.Ink : (overdueDayCount > 0 ? Theme.Red : Theme.Mist)
            });
            if (count > 0)
            {
                dayRow.Children.Add(new Ellipse
                {
                    Width = 4,
                    Height = 4,
                    Fill = overdueDayCount > 0 ? Theme.Red : Theme.Accent,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(3, 1, 0, 0)
                });
            }
            st.Children.Add(dayRow);
            btn.Child = st;
            btn.MouseLeftButtonUp += (_, _) =>
            {
                _selectedTodoDate = dateKey;
                _customTodoWarning = null;
                _warningDismissedForCurrentSelection = false;
                RenderTodoCalendar();
            };
            WeekStripGrid.Children.Add(btn);
        }

        UpdateTodoWarningBanner();
        UpdateTabHighlight();

        TodoListStack.Children.Clear();
        var items = _settings.Todos
            .Where(t => t.Date == _selectedTodoDate)
            .OrderBy(t => t.IsDone)
            .ThenBy(t => t.Time)
            .ToList();

        if (items.Count == 0)
        {
            TodoListStack.Children.Add(new TextBlock
            {
                Text = "Belum ada agenda di hari ini.",
                FontSize = 11.5,
                Foreground = Theme.Faint,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 20, 0, 0)
            });
            return;
        }

        var iconFont = (FontFamily)FindResource("Icons");

        foreach (var item in items)
        {
            var dueState = GetTodoDueState(item, now, out var rem);
            bool isOverdue = dueState == TodoDueState.Overdue;
            bool isSoon = dueState == TodoDueState.DueSoon;

            var row = new Border
            {
                Background = isOverdue ? Theme.DueBg : Theme.CardBg,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 5, 8, 5),
                Margin = new Thickness(0, 0, 0, 4)
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var chk = new Border
            {
                Width = 15,
                Height = 15,
                CornerRadius = new CornerRadius(4),
                Background = item.IsDone ? Theme.Accent : Brushes.Transparent,
                BorderBrush = item.IsDone ? Theme.Accent : (isOverdue ? Theme.Red : Theme.Faint),
                BorderThickness = new Thickness(1.2),
                Margin = new Thickness(0, 0, 9, 0),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Child = item.IsDone
                    ? new TextBlock
                    {
                        Text = "\uE73E",
                        FontFamily = iconFont,
                        FontSize = 9,
                        Foreground = Theme.OnLight,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                    : null
            };
            chk.MouseLeftButtonUp += (_, _) =>
            {
                item.IsDone = !item.IsDone;
                if (item.IsDone) _customTodoWarning = null;
                _settings.Save();
                RenderTodoCalendar();
            };
            g.Children.Add(chk);

            var timeTb = new TextBlock
            {
                Text = item.Time,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = item.IsDone ? Theme.Faint : (isOverdue ? Theme.Red : (isSoon ? Theme.Amber : Theme.Mist)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(timeTb, 1);
            g.Children.Add(timeTb);

            var titleTb = new TextBlock
            {
                Text = item.Title,
                FontSize = 12,
                Foreground = item.IsDone ? Theme.Faint : Theme.Ink,
                TextDecorations = item.IsDone ? TextDecorations.Strikethrough : null,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(titleTb, 2);
            g.Children.Add(titleTb);

            if (isOverdue || isSoon)
            {
                string statusText = isOverdue
                    ? "Lewat"
                    : $"{Math.Max(1, (int)Math.Ceiling(rem.TotalMinutes))}m";

                var statusTb = new TextBlock
                {
                    Text = statusText,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isOverdue ? Theme.Red : Theme.Amber,
                    Margin = new Thickness(6, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(statusTb, 3);
                g.Children.Add(statusTb);
            }

            var delBtn = new Button
            {
                Style = (Style)FindResource("GhostIcon"),
                Width = 20,
                Height = 20,
                FontSize = 8.5,
                Content = "\uE711"
            };
            delBtn.Click += (_, _) =>
            {
                _settings.Todos.Remove(item);
                _customTodoWarning = null;
                _settings.Save();
                RenderTodoCalendar();
            };
            Grid.SetColumn(delBtn, 4);
            g.Children.Add(delBtn);

            row.Child = g;
            TodoListStack.Children.Add(row);
        }
    }

    private void AddTodoFromInput()
    {
        string title = TodoTitleInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(title)) return;
        string time = NormalizeTimeInput(TodoTimeInput.Text);
        TodoTimeInput.Text = time;

        var newItem = new TodoItem
        {
            Title = title,
            Time = time,
            Date = _selectedTodoDate,
            IsDone = false
        };

        _settings.Todos.Add(newItem);
        _settings.Save();

        var now = DateTime.Now;
        var dueState = GetTodoDueState(newItem, now, out var rem);
        if (dueState == TodoDueState.Overdue)
        {
            _notifiedDueTodoIds.Add(newItem.Id);
            _notifiedSoonTodoIds.Add(newItem.Id);
            _customTodoWarning = $"\"{newItem.Title}\" ({newItem.Time}) sudah melewati waktu jatuh tempo.";
            _warningDismissedForCurrentSelection = false;
            _compactDueAlertText = $"Jatuh tempo · {newItem.Title} ({newItem.Time})";
            _compactDueAlertUntil = now.AddSeconds(14);
            PlayAlertSound(ChimeKind.Alert);
        }
        else if (dueState == TodoDueState.DueSoon)
        {
            int mins = Math.Max(1, (int)Math.Ceiling(rem.TotalMinutes));
            _notifiedSoonTodoIds.Add(newItem.Id);
            _customTodoWarning = $"\"{newItem.Title}\" ({newItem.Time}) jatuh tempo dalam {mins} menit.";
            _warningDismissedForCurrentSelection = false;
            _compactSmartAlertText = $"{mins} mnt lagi · {newItem.Title} ({newItem.Time})";
            _compactSmartAlertBrush = Theme.Amber;
            _compactSmartAlertUntil = now.AddSeconds(12);
            PlayAlertSound(ChimeKind.Gentle);
        }
        else
        {
            _customTodoWarning = null;
            _warningDismissedForCurrentSelection = false;
        }

        TodoTitleInput.Text = "";
        Keyboard.ClearFocus();
        Native.AllowKeyboardFocus(this, false);
        RenderTodoCalendar();
        ApplyShape();
    }

    // ================= Halaman 4: Clipboard =================

    private void RenderClipboardPage()
    {
        ClipboardStack.Children.Clear();
        var items = _clipboard.Items;
        ClipCountText.Text = items.Count > 0 ? $"{items.Count} tersimpan · klik untuk menyalin" : "Riwayat clipboard";
        ClipClearBtn.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (items.Count == 0)
        {
            ClipboardStack.Children.Add(new TextBlock
            {
                Text = "Teks yang kamu salin (Ctrl+C) akan muncul di sini.",
                FontSize = 11.5,
                Foreground = Theme.Faint,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 28, 0, 0)
            });
            return;
        }

        foreach (var entry in items)
        {
            var card = new Border
            {
                Background = Theme.CardBg,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 4),
                Cursor = Cursors.Hand
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string oneLine = entry.Text.Replace("\r", " ").Replace("\n", " ");
            var txt = new TextBlock
            {
                Text = oneLine,
                FontSize = 11.8,
                Foreground = Theme.Ink,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var stamp = new TextBlock
            {
                Text = entry.Time.ToString("HH:mm"),
                FontSize = 10.5,
                Foreground = Theme.Faint,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(stamp, 1);
            g.Children.Add(txt);
            g.Children.Add(stamp);
            card.Child = g;

            card.MouseEnter += (_, _) => card.Background = Theme.CardHover;
            card.MouseLeave += (_, _) => card.Background = Theme.CardBg;
            card.MouseLeftButtonUp += (_, _) =>
            {
                _clipboard.CopyAgain(entry.Text);
                stamp.Text = "Disalin";
                stamp.Foreground = Theme.AccentSoft;
            };

            ClipboardStack.Children.Add(card);
        }
    }

    // ================= Media =================

    private void OnMediaChanged()
    {
        bool has = _media.HasMedia;

        MediaView.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        IdleView.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        Bars.Visibility = has ? Visibility.Visible : Visibility.Collapsed;

        TitleText.Text = _media.Title;
        ArtistText.Text = _media.Artist;

        if (!ReferenceEquals(_shownThumb, _media.Thumbnail))
        {
            _shownThumb = _media.Thumbnail;
            CompactArtBrush.ImageSource = _shownThumb;
            ExpArtBrush.ImageSource = _shownThumb;
            ArtPlaceholder.Visibility = _shownThumb == null ? Visibility.Visible : Visibility.Collapsed;
        }
        CompactArt.Visibility = has && _shownThumb != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateMascotVisibility();

        var targetAccent = has ? _media.Accent : Theme.AccentColor;
        if (targetAccent != _shownAccent)
        {
            _shownAccent = targetAccent;
            _accent.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(_shownAccent, TimeSpan.FromMilliseconds(500)));
        }

        AnimatePlayPauseIcon(_media.IsPlaying);
        SetBars(has && _media.IsPlaying);

        if (_settings.LyricsOn && has) LoadLyrics();

        _tick.Interval = TimeSpan.FromMilliseconds((has && _media.IsPlaying) || _pomoRunning ? 80 : 500);
        if (!_tick.IsEnabled) _tick.Start();

        Tick();
        ApplyShape();
    }

    private void AnimatePlayPauseIcon(bool isPlaying)
    {
        if (_lastPlayState == isPlaying) return;
        _lastPlayState = isPlaying;

        PlayPauseIcon.Text = isPlaying ? "\uE769" : "\uE768";
        var ease = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(180);

        PlayPauseIconScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.7, 1.0, dur) { EasingFunction = ease });
        PlayPauseIconScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.7, 1.0, dur) { EasingFunction = ease });
    }

    private void SetBars(bool on)
    {
        if (on == _barsRunning) return;
        _barsRunning = on;

        double[] durations = { 0.42, 0.55, 0.36, 0.48 };
        for (int i = 0; i < _barScales.Count; i++)
        {
            var st = _barScales[i];
            if (on)
            {
                var a = new DoubleAnimation(0.25, 1.0, TimeSpan.FromSeconds(durations[i % durations.Length]))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    BeginTime = TimeSpan.FromSeconds(i * 0.11),
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                };
                Timeline.SetDesiredFrameRate(a, 30);
                st.BeginAnimation(ScaleTransform.ScaleYProperty, a);
            }
            else
            {
                st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                st.ScaleY = 0.25;
            }
        }
    }

    private void OnTrackClick(object sender, MouseButtonEventArgs e)
    {
        var dur = _media.Duration;
        if (dur <= TimeSpan.Zero || Track.ActualWidth <= 0) return;
        double ratio = Math.Clamp(e.GetPosition(Track).X / Track.ActualWidth, 0, 1);
        _media.Seek(TimeSpan.FromMilliseconds(dur.TotalMilliseconds * ratio));
    }

    // ================= Tick =================

    private void Tick()
    {
        var now = DateTime.Now;
        string hm = now.ToString("HH:mm");
        HeaderTime.Text = hm;
        BigClock.Text = hm;
        IdleDate.Text = now.ToString("dddd, d MMMM", _id);

        if (now.Second != _lastDueCheckSecond)
        {
            _lastDueCheckSecond = now.Second;
            CheckTodoDueWarnings(now);
            CheckPrayerAndBatteryAlerts(now);
        }

        if (!_media.HasMedia && _activeTab == "Music")
            UpdateIdleDashboard();

        if (_pomoRunning)
        {
            int elapsed = (int)(now - _lastPomoTick).TotalSeconds;
            if (elapsed >= 1)
            {
                _lastPomoTick = now;
                _pomoSecondsLeft -= elapsed;
                if (_pomoSecondsLeft <= 0)
                {
                    _pomoRunning = false;
                    _pomoSecondsLeft = 25 * 60;
                    _settings.FocusSessionsToday++;
                    _settings.FocusMinutesToday += 25;
                    _settings.Save();
                    _compactSmartAlertText = "Sesi fokus 25 menit selesai!";
                    _compactSmartAlertBrush = Theme.Green;
                    _compactSmartAlertUntil = now.AddSeconds(14);
                    PlayAlertSound(ChimeKind.Prayer);
                    ApplyShape();
                }
                if (_activeTab == "Widgets") RenderWidgets();
            }
        }

        UpdateStatusRing();

        string? live = null;
        if (_media.HasMedia)
        {
            if (++_syncTickCounter >= 10)
            {
                _syncTickCounter = 0;
                _media.SyncTimeline();
            }

            if (_settings.LyricsOn && _lyricsStatus != "Mencari lirik…")
            {
                double curDurSec = _media.Duration.TotalSeconds;
                bool durBecameAvailable = curDurSec > 5 && (_lyricsLoadedDurationSec <= 5 || Math.Abs(curDurSec - _lyricsLoadedDurationSec) > 2.5);
                bool canAutoRetry = _lyrics == null && _lyricsRetryCount > 0 && _lyricsRetryCount <= 4 && now >= _nextLyricsRetryAt;
                if (durBecameAvailable || canAutoRetry)
                {
                    LoadLyrics(force: true);
                }
            }

            var pos = _media.Position;
            var dur = _media.Duration;
            PosText.Text = Fmt(pos);
            RemText.Text = dur > TimeSpan.Zero ? "-" + Fmt(dur - pos) : "";
            double ratio = dur.TotalMilliseconds > 0 ? Math.Clamp(pos.TotalMilliseconds / dur.TotalMilliseconds, 0, 1) : 0;
            double fillW = Math.Max(0, Track.ActualWidth * ratio);
            TrackFill.Width = fillW;
            TrackThumb.Margin = new Thickness(fillW - 4.5, 0, 0, 0);

            if (_settings.LyricsOn) live = UpdateLyrics(pos);
        }

        bool hasActiveDueAlert = !string.IsNullOrWhiteSpace(_compactDueAlertText) && now < _compactDueAlertUntil;
        bool hasActiveSmartAlert = _settings.PrayerAndBatteryAlertsEnabled &&
                                   !string.IsNullOrWhiteSpace(_compactSmartAlertText) &&
                                   now < _compactSmartAlertUntil;

        if (hasActiveDueAlert)
        {
            CompactText.Text = _compactDueAlertText!;
            CompactText.Foreground = Theme.Red;
        }
        else if (hasActiveSmartAlert)
        {
            CompactText.Text = _compactSmartAlertText!;
            CompactText.Foreground = _compactSmartAlertBrush;
        }
        else if (live != null)
        {
            CompactText.Text = live;
            CompactText.Foreground = Theme.Ink;
        }
        else if (_pomoRunning)
        {
            var ts = TimeSpan.FromSeconds(_pomoSecondsLeft);
            CompactText.Text = $"{ts.Minutes:00}:{ts.Seconds:00}";
            CompactText.Foreground = Theme.AccentSoft;
        }
        else if (_media.HasMedia)
        {
            CompactText.Text = string.IsNullOrWhiteSpace(_media.Artist)
                ? _media.Title
                : $"{_media.Title} · {_media.Artist}";
            CompactText.Foreground = Theme.Ink;
        }
        else
        {
            int overdueCount = CountOverdueTodos(now);
            if (overdueCount > 0)
            {
                CompactText.Text = $"{hm} · {overdueCount} agenda";
                CompactText.Foreground = Theme.Red;
            }
            else
            {
                CompactText.Text = hm;
                CompactText.Foreground = Theme.Ink;
            }
        }

        bool wasLive = _liveLyric;
        _liveLyric = live != null || hasActiveDueAlert || hasActiveSmartAlert;
        if (wasLive != _liveLyric) ApplyShape();
    }

    private void CheckPrayerAndBatteryAlerts(DateTime now)
    {
        // 1. Cek Waktu Sholat / Adzan (Pengingat 10 menit sebelum & saat masuk waktu sholat)
        if (_settings.PrayerAlertsEnabled && _settings.PrayerAndBatteryAlertsEnabled)
        {
            string dayKey = now.ToString("yyyy-MM-dd");
            var prayers = SystemInfoService.GetPrayerTimes(now.Date, _settings.PrayerCity);
            foreach (var p in prayers)
            {
                double diffMins = (p.Time - now.TimeOfDay).TotalMinutes;

                // Tepat masuk waktu sholat (toleransi 0 s/d -2 menit)
                if (diffMins <= 0 && diffMins >= -2.0)
                {
                    string dueKey = $"{dayKey}:{p.Name}:due";
                    if (_notifiedPrayerKeys.Add(dueKey))
                    {
                        _notifiedPrayerKeys.Add($"{dayKey}:{p.Name}:soon");
                        _compactSmartAlertText = $"Waktunya Sholat {p.Name} · {p.Time:hh\\:mm} ({_settings.PrayerCity})";
                        _compactSmartAlertBrush = Theme.AccentSoft;
                        _compactSmartAlertUntil = now.AddSeconds(18);

                        PlayAlertSound(ChimeKind.Prayer);

                        if (_activeTab == "Widgets") RenderWidgets();
                        ApplyShape();
                    }
                }
                // 10 menit sebelum waktu sholat tiba
                else if (diffMins > 0 && diffMins <= 10.0 && diffMins >= 8.5)
                {
                    string soonKey = $"{dayKey}:{p.Name}:soon";
                    if (_notifiedPrayerKeys.Add(soonKey))
                    {
                        int minsLeft = Math.Max(1, (int)Math.Ceiling(diffMins));
                        _compactSmartAlertText = $"{minsLeft} mnt menuju {p.Name} · {p.Time:hh\\:mm}";
                        _compactSmartAlertBrush = Theme.AccentSoft;
                        _compactSmartAlertUntil = now.AddSeconds(12);
                        PlayAlertSound(ChimeKind.Gentle);
                        ApplyShape();
                    }
                }
            }
        }

        if (!_settings.PrayerAndBatteryAlertsEnabled) return;

        // 2. Cek Status Baterai Lemah (<= 20%, <= 10%) & Pengisian Daya
        var (pct, charging) = SystemInfoService.GetBatteryInfo();
        if (_lastBatteryCharging == null)
        {
            _lastBatteryCharging = charging;
        }
        else if (charging != _lastBatteryCharging.Value)
        {
            _lastBatteryCharging = charging;
            if (charging)
            {
                _warnedBatteryLow20 = false;
                _warnedBatteryCritical10 = false;
                if (_compactSmartAlertText != null && _compactSmartAlertText.StartsWith("Baterai", StringComparison.Ordinal))
                {
                    _compactSmartAlertText = null;
                    _compactSmartAlertUntil = DateTime.MinValue;
                }
                OnSystemHudTriggered(new HudEvent(HudKind.Volume, "\uEA93", true, "Mengisi daya", $"{pct}%", pct / 100.0, true));
            }
        }

        if (charging || pct > 25)
        {
            _warnedBatteryLow20 = false;
            _warnedBatteryCritical10 = false;
        }
        else if (!charging)
        {
            if (pct <= 10 && !_warnedBatteryCritical10)
            {
                _warnedBatteryCritical10 = true;
                _warnedBatteryLow20 = true;
                _compactSmartAlertText = $"Baterai kritis · {pct}% — segera hubungkan charger";
                _compactSmartAlertBrush = Theme.Red;
                _compactSmartAlertUntil = now.AddSeconds(16);

                PlayAlertSound(ChimeKind.Alert);
                ApplyShape();
            }
            else if (pct <= 20 && !_warnedBatteryLow20)
            {
                _warnedBatteryLow20 = true;
                _compactSmartAlertText = $"Baterai lemah · {pct}% — hubungkan pengisi daya";
                _compactSmartAlertBrush = Theme.Amber;
                _compactSmartAlertUntil = now.AddSeconds(14);

                PlayAlertSound(ChimeKind.Alert);
                ApplyShape();
            }
        }
    }

    private static string Fmt(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    // ================= Lirik =================

    private void ToggleLyrics()
    {
        _settings.LyricsOn = !_settings.LyricsOn;
        _settings.Save();
        UpdateLyricsButton();
        _lyricsTrackKey = "";
        _lyricIdx = int.MinValue;
        _lyricsRetryCount = 0;
        if (_settings.LyricsOn)
        {
            LyricsService.ClearCache();
            if (_media.HasMedia) LoadLyrics(force: true);
        }
        Tick();
        ApplyShape(force: true);
    }

    private void UpdateLyricsButton()
    {
        LyricsBtn.Background = _settings.LyricsOn ? Theme.AccentTint : Theme.CardBg;
        LyricsBtn.Foreground = _settings.LyricsOn ? Theme.AccentSoft : Theme.Mist;
    }

    private void UpdateLyricsUIWhenEmpty()
    {
        _lyricIdx = -999;
        foreach (var l in _lyricLines) { l.Text = ""; l.Tag = null; }
        Lyric1.Text = _lyricsStatus;
        Lyric2.Text = string.IsNullOrWhiteSpace(_media.Artist)
            ? _media.Title
            : $"{_media.Title} · {_media.Artist}";
    }

    private async void LoadLyrics(bool force = false)
    {
        if (!_media.HasMedia || string.IsNullOrWhiteSpace(_media.Title)) return;

        string trackKey = (_media.Title.Trim() + "\u0001" + _media.Artist.Trim()).ToLowerInvariant();
        double curDurSec = _media.Duration.TotalSeconds;
        bool hasValidDur = curDurSec > 5;
        bool sameDur = (!hasValidDur && _lyricsLoadedDurationSec <= 5) ||
                       (hasValidDur && _lyricsLoadedDurationSec > 5 && Math.Abs(curDurSec - _lyricsLoadedDurationSec) <= 2.0);

        if (!force && trackKey == _lyricsTrackKey)
        {
            if (_lyrics != null && _lyrics.Count > 0 && sameDur) return;
            if (_lyricsStatus == "Mencari lirik…" && sameDur) return;
            if (_lyrics == null && sameDur && DateTime.Now < _nextLyricsRetryAt) return;
        }

        bool sameTrack = trackKey == _lyricsTrackKey;
        if (!sameTrack || !sameDur)
        {
            _lyricsRetryCount = 0;
            _lyrics = null;
        }

        _lyricsTrackKey = trackKey;
        _lyricsLoadedDurationSec = hasValidDur ? curDurSec : -1;
        int reqId = ++_lyricsReqId;

        if (_lyrics == null)
        {
            _lyricsStatus = "Mencari lirik…";
            UpdateLyricsUIWhenEmpty();
        }

        List<LyricLine>? result = null;
        try
        {
            result = await LyricsService.GetAsync(_media.Title, _media.Artist, _media.Album, _media.Duration);
        }
        catch { }

        if (reqId != _lyricsReqId) return;

        if (result != null && result.Count > 0)
        {
            _lyrics = result;
            _lyricsStatus = "";
            _lyricIdx = int.MinValue;
            _lyricsRetryCount = 0;
        }
        else if (_lyrics == null)
        {
            _lyricsRetryCount++;
            _nextLyricsRetryAt = DateTime.Now.AddSeconds(3.5);
            _lyricsStatus = "Lirik belum tersedia";
            UpdateLyricsUIWhenEmpty();
        }

        Tick();
        ApplyShape();
    }

    private string? UpdateLyrics(TimeSpan pos)
    {
        if (_lyrics == null || _lyrics.Count == 0)
        {
            if (Lyric1.Text != _lyricsStatus)
            {
                UpdateLyricsUIWhenEmpty();
            }
            return null;
        }

        // Beri lead-in halus 200ms hanya setelah melewati fase intro agar transisi baris terasa responsif namun tidak mendahului intro
        var firstTime = _lyrics[0].Time;
        var p = pos >= firstTime - TimeSpan.FromMilliseconds(220)
            ? pos + TimeSpan.FromMilliseconds(200)
            : pos;

        int idx = -1;
        int lo = 0, hi = _lyrics.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_lyrics[mid].Time <= p) { idx = mid; lo = mid + 1; }
            else hi = mid - 1;
        }

        if (idx == -1)
        {
            double remainSec = Math.Max(0, (firstTime - pos).TotalSeconds);
            int countdownSec = (int)Math.Ceiling(remainSec);

            if (_lyricIdx != -1 || countdownSec != _lastIntroCountdownSec)
            {
                _lyricIdx = -1;
                _lastIntroCountdownSec = countdownSec;

                // Saat masih Intro: baris aktif (Lyric1) menampilkan status Intro, sedangkan baris di bawahnya (Lyric2..4) menampilkan preview bait pertama
                Lyric0.Text = "";
                Lyric0.Tag = null;
                Lyric1.Text = remainSec > 3.0 ? $"♪  Intro ({countdownSec}d)" : "♪  Intro…";
                Lyric1.Tag = TimeSpan.Zero;

                for (int k = 2; k < _lyricLines.Length; k++)
                {
                    int li = k - 2;
                    var tb = _lyricLines[k];
                    if (li < _lyrics.Count)
                    {
                        tb.Text = Display(_lyrics[li].Text);
                        tb.Tag = _lyrics[li].Time;
                    }
                    else
                    {
                        tb.Text = "";
                        tb.Tag = null;
                    }
                }
            }

            // Jangan tampilkan lirik baris pertama di Notch Compact sebelum intro benar-benar selesai!
            // Selama intro masih berlangsung, kembalikan null agar Notch Compact tetap menampilkan "Judul · Penyanyi".
            return null;
        }

        if (idx != _lyricIdx)
        {
            bool forward = _lyricIdx != int.MinValue && idx == _lyricIdx + 1;
            _lyricIdx = idx;
            _lastIntroCountdownSec = -1;

            for (int k = 0; k < _lyricLines.Length; k++)
            {
                int li = idx - 1 + k;
                var tb = _lyricLines[k];
                if (li >= 0 && li < _lyrics.Count)
                {
                    tb.Text = Display(_lyrics[li].Text);
                    tb.Tag = _lyrics[li].Time;
                }
                else if (li == -1)
                {
                    tb.Text = "·";
                    tb.Tag = TimeSpan.Zero;
                }
                else
                {
                    tb.Text = "";
                    tb.Tag = null;
                }
            }

            if (forward)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                LyricsShift.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
                Lyric1.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.4, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
            }
        }

        return string.IsNullOrWhiteSpace(_lyrics[idx].Text) ? "♪  Instrumental" : Display(_lyrics[idx].Text);
    }

    private static string Display(string text) => string.IsNullOrWhiteSpace(text) ? "·" : text;

    // ================= Bentuk & Animasi Notch =================

    private void ApplyShape(bool force = false)
    {
        var now = DateTime.Now;
        bool has = _media.HasMedia;
        bool lyricsWide = _activeTab == "Music" && _settings.LyricsOn && has;
        bool hasActiveDueAlert = !string.IsNullOrWhiteSpace(_compactDueAlertText) && now < _compactDueAlertUntil;
        bool hasActiveSmartAlert = _settings.PrayerAndBatteryAlertsEnabled &&
                                   !string.IsNullOrWhiteSpace(_compactSmartAlertText) &&
                                   now < _compactSmartAlertUntil;
        bool hasAnyAlert = hasActiveDueAlert || hasActiveSmartAlert;
        bool hudActive = now < _hudActiveUntil;
        int overdueCount = CountOverdueTodos(now);

        Expanded.Width = lyricsWide ? OpenLyricsW : OpenW;
        LyricsPane.Visibility = lyricsWide ? Visibility.Visible : Visibility.Collapsed;

        double compactW = hudActive ? ClosedHudW
                        : hasAnyAlert ? ClosedLyricW
                        : _settings.AutoHidePanel ? 180
                        : !has ? (overdueCount > 0 ? 236 : ClosedIdleW)
                        : (_liveLyric || (_settings.LyricsOn && has)) ? ClosedLyricW
                        : ClosedMediaW;
        Compact.Width = compactW;

        double w, h, r;
        if (_expanded)
        {
            w = Expanded.Width;
            h = OpenH;
            r = OpenR;
        }
        else if (_settings.AutoHidePanel && !hasAnyAlert && !hudActive)
        {
            w = 180;
            h = HiddenH;
            r = 0;
        }
        else
        {
            h = ClosedH;
            r = ClosedR;
            w = compactW;
        }

        if (!force && w == _targetW && h == _targetH) return;

        bool heightChanged = h != _targetH || force;
        bool opening = h > _targetH;
        _targetW = w;
        _targetH = h;

        UpdateMascotRenderHook();

        double secs = opening ? 0.30 : 0.25;
        _animatingUntil = DateTime.Now.AddSeconds(secs + 0.04);

        // Ambil satu sampel backdrop untuk ukuran target secara asinkron di awal ekspansi, lalu kunci selama animasi berjalan
        if (_settings.GlassStyle && opening)
        {
            CaptureGlassBackdrop(forceDuringAnim: true);
        }

        AnimateSmooth(Notch, WidthProperty, w, secs);
        AnimateSmooth(Notch, HeightProperty, h, secs);
        AnimateSmooth(FloatShadow, WidthProperty, w, secs);
        AnimateSmooth(FloatShadow, HeightProperty, h, secs);
        AnimateSmooth(this, RadiusProperty, r, secs);

        bool fullyHidden = !_expanded && _settings.AutoHidePanel && !hudActive && !hasAnyAlert;
        Fade(NotchRow, fullyHidden ? 0 : 1, 0, fullyHidden ? 0.18 : 0.14);

        if (heightChanged)
        {
            bool showCompact = !_expanded && h >= ClosedH;
            Fade(Compact, showCompact ? 1 : 0, _expanded ? 0 : 0.09, _expanded ? 0.07 : 0.16);
            Fade(Expanded, _expanded ? 1 : 0, _expanded ? 0.05 : 0, _expanded ? 0.18 : 0.07);
            Expanded.IsHitTestVisible = _expanded;
        }
    }

    private static void AnimateSmooth(UIElement target, DependencyProperty dp, double to, double secs)
    {
        if (target.GetValue(dp) is double cur && (double.IsNaN(cur) || double.IsInfinity(cur)))
        {
            target.BeginAnimation(dp, null);
            target.SetValue(dp, to);
            return;
        }

        var anim = new DoubleAnimation(to, TimeSpan.FromSeconds(secs))
        {
            EasingFunction = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut },
        };
        Timeline.SetDesiredFrameRate(anim, 120);
        target.BeginAnimation(dp, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private static void Fade(UIElement target, double to, double delay, double secs)
    {
        var anim = new DoubleAnimation(to, TimeSpan.FromSeconds(secs))
        {
            BeginTime = TimeSpan.FromSeconds(delay),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        Timeline.SetDesiredFrameRate(anim, 120);
        target.BeginAnimation(OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }
}
