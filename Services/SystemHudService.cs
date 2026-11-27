using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Kala.Services;

public enum HudKind
{
    Volume,
    Brightness,
    CapsLock,
    NumLock
}

/// <param name="Icon">Glyph Segoe Fluent Icons (IconIsGlyph = true) atau teks pendek (mis. "A", "1").</param>
public sealed record HudEvent(HudKind Kind, string Icon, bool IconIsGlyph, string Label, string ValueText, double? Ratio, bool IsActive = true);

/// <summary>
/// Memantau Volume/Mute (CoreAudio), Kecerahan layar (PowerSettingNotification), Caps Lock &amp; Num Lock
/// untuk HUD di notch. Endpoint audio di-cache supaya polling tidak membebani thread UI.
/// </summary>
public sealed class SystemHudService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern short GetKeyState(int nVirtKey);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

    private const int VK_CAPITAL = 0x14;
    private const int VK_NUMLOCK = 0x90;
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;

    private static Guid GuidVideoBrightness = new("aded5e82-b909-4619-9949-f5d71dac0bcb");

    private bool _initialized;
    private bool _lastCaps, _lastNum;
    private int _lastVol = -1;
    private bool _lastMuted;
    private int _lastBrightness = -1;
    private bool _gotInitialBrightness;
    private DateTime _suppressPollUntil = DateTime.MinValue;

    private CoreAudio.Endpoint? _endpoint;
    private DateTime _endpointRefreshAt = DateTime.MinValue;

    public event Action<HudEvent>? HudTriggered;

    public static Point GetCursorScreenPixel() =>
        GetCursorPos(out var pt) ? new Point(pt.X, pt.Y) : new Point(0, 0);

    public static bool IsCapsLockOn() => (GetKeyState(VK_CAPITAL) & 1) != 0;
    public static bool IsNumLockOn() => (GetKeyState(VK_NUMLOCK) & 1) != 0;

    public void AttachWindow(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
            RegisterPowerSettingNotification(hwnd, ref GuidVideoBrightness, 0);
        }
        catch { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_POWERBROADCAST || wParam.ToInt32() != PBT_POWERSETTINGCHANGE || lParam == IntPtr.Zero)
            return IntPtr.Zero;
        try
        {
            var s = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
            if (s.PowerSetting != GuidVideoBrightness) return IntPtr.Zero;

            int b = Math.Clamp((int)s.Data, 0, 100);
            if (!_gotInitialBrightness)
            {
                _gotInitialBrightness = true;
                _lastBrightness = b;
            }
            else if (b != _lastBrightness)
            {
                _lastBrightness = b;
                HudTriggered?.Invoke(new HudEvent(HudKind.Brightness, "\uE706", true, "Kecerahan", $"{b}", b / 100.0));
            }
        }
        catch { }
        return IntPtr.Zero;
    }

    public void Poll()
    {
        bool caps = IsCapsLockOn();
        bool num = IsNumLockOn();

        if (!_initialized)
        {
            _lastCaps = caps;
            _lastNum = num;
            if (TryGetMasterVolume(out int v, out bool m)) { _lastVol = v; _lastMuted = m; }
            _initialized = true;
            return;
        }

        if (caps != _lastCaps)
        {
            _lastCaps = caps;
            HudTriggered?.Invoke(new HudEvent(HudKind.CapsLock, "A", false, "Caps Lock", caps ? "Aktif" : "Mati", null, caps));
        }

        if (num != _lastNum)
        {
            _lastNum = num;
            HudTriggered?.Invoke(new HudEvent(HudKind.NumLock, "1", false, "Num Lock", num ? "Aktif" : "Mati", null, num));
        }

        if (DateTime.Now >= _suppressPollUntil && TryGetMasterVolume(out int vol, out bool muted))
        {
            if (_lastVol < 0)
            {
                _lastVol = vol;
                _lastMuted = muted;
            }
            else if (vol != _lastVol || muted != _lastMuted)
            {
                _lastVol = vol;
                _lastMuted = muted;
                RaiseVolume(vol, muted);
            }
        }
    }

    public static string VolumeGlyph(int pct, bool muted) =>
        muted ? "\uE74F" : pct == 0 ? "\uE992" : pct < 34 ? "\uE993" : pct < 67 ? "\uE994" : "\uE995";

    private void RaiseVolume(int pct, bool muted)
    {
        HudTriggered?.Invoke(new HudEvent(
            HudKind.Volume, VolumeGlyph(pct, muted), true, "Volume",
            muted ? "Bisu" : $"{pct}", muted ? 0 : pct / 100.0, !muted));
    }

    public void StepMasterVolume(int deltaPercent)
    {
        var ep = GetEndpoint();
        if (ep == null) return;
        try
        {
            ep.Volume.GetMasterVolumeLevelScalar(out float cur);
            ep.Volume.GetMute(out bool muted);

            int target = Math.Clamp((int)Math.Round(cur * 100f) + deltaPercent, 0, 100);
            var ctx = Guid.Empty;
            ep.Volume.SetMasterVolumeLevelScalar(target / 100f, ref ctx);
            if (muted && deltaPercent > 0)
            {
                ep.Volume.SetMute(false, ref ctx);
                muted = false;
            }

            _lastVol = target;
            _lastMuted = muted;
            _suppressPollUntil = DateTime.Now.AddMilliseconds(300);
            RaiseVolume(target, muted);
        }
        catch { ResetEndpoint(); }
    }

    public void ToggleMute()
    {
        var ep = GetEndpoint();
        if (ep == null) return;
        try
        {
            ep.Volume.GetMasterVolumeLevelScalar(out float cur);
            ep.Volume.GetMute(out bool muted);
            var ctx = Guid.Empty;
            ep.Volume.SetMute(!muted, ref ctx);

            int pct = Math.Clamp((int)Math.Round(cur * 100f), 0, 100);
            _lastVol = pct;
            _lastMuted = !muted;
            _suppressPollUntil = DateTime.Now.AddMilliseconds(300);
            RaiseVolume(pct, !muted);
        }
        catch { ResetEndpoint(); }
    }

    public bool TryGetMasterVolume(out int percent, out bool muted)
    {
        percent = 0;
        muted = false;
        var ep = GetEndpoint();
        if (ep == null) return false;
        try
        {
            ep.Volume.GetMasterVolumeLevelScalar(out float level);
            ep.Volume.GetMute(out muted);
            percent = Math.Clamp((int)Math.Round(level * 100f), 0, 100);
            return true;
        }
        catch
        {
            ResetEndpoint();
            return false;
        }
    }

    /// <summary>Endpoint di-cache &amp; disegarkan tiap 4 detik (menangkap pergantian headset/speaker).</summary>
    private CoreAudio.Endpoint? GetEndpoint()
    {
        if (_endpoint != null && DateTime.Now < _endpointRefreshAt) return _endpoint;
        ResetEndpoint();
        _endpoint = CoreAudio.GetDefault();
        _endpointRefreshAt = DateTime.Now.AddSeconds(4);
        return _endpoint;
    }

    private void ResetEndpoint()
    {
        _endpoint?.Dispose();
        _endpoint = null;
    }

    // ================= CoreAudio COM Interop =================

    private static class CoreAudio
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioEndpointVolume
        {
            int RegisterControlChangeNotify(IntPtr pNotify);
            int UnregisterControlChangeNotify(IntPtr pNotify);
            int GetChannelCount(out uint pnChannelCount);
            int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
            int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
            int GetMasterVolumeLevel(out float pfLevelDB);
            int GetMasterVolumeLevelScalar(out float pfLevel);
            int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
            int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
            int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        public sealed class Endpoint : IDisposable
        {
            public IAudioEndpointVolume Volume { get; }
            private readonly object _device, _enumerator;

            public Endpoint(IAudioEndpointVolume v, object device, object enumerator)
            {
                Volume = v;
                _device = device;
                _enumerator = enumerator;
            }

            public void Dispose()
            {
                foreach (var o in new object[] { Volume, _device, _enumerator })
                {
                    try { if (Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); } catch { }
                }
            }
        }

        public static Endpoint? GetDefault()
        {
            IMMDeviceEnumerator? en = null;
            IMMDevice? dev = null;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                if (en.GetDefaultAudioEndpoint(0, 1, out dev) != 0 || dev == null) return null;

                var iid = typeof(IAudioEndpointVolume).GUID;
                if (dev.Activate(ref iid, 23, IntPtr.Zero, out object o) != 0 || o is not IAudioEndpointVolume v) return null;
                return new Endpoint(v, dev, en);
            }
            catch
            {
                try { if (dev != null) Marshal.ReleaseComObject(dev); } catch { }
                try { if (en != null) Marshal.ReleaseComObject(en); } catch { }
                return null;
            }
        }
    }
}
