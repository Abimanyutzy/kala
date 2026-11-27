using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace Kala;

internal static class Native
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOPMOST = 0x00000008L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L; // tidak muncul di Alt+Tab / taskbar
    private const long WS_EX_NOACTIVATE = 0x08000000L; // klik tidak mencuri fokus

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint SWP_NOSENDCHANGING = 0x0400;

    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const int WM_ACTIVATEAPP = 0x001C;
    private const int WM_DISPLAYCHANGE = 0x007E;

    private static IntPtr _lastForegroundHwnd;
    private static DateTime _nextForceTopmostAt = DateTime.MinValue;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    /// <summary>
    /// Membuat jendela berperilaku seperti hardware overlay: selalu paling atas (HWND_TOPMOST),
    /// tidak muncul di Alt+Tab, tidak mencuri fokus, &amp; tidak pernah tertimpa saat membuka Chrome/aplikasi lain.
    /// </summary>
    public static void MakeOverlay(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));

        var src = HwndSource.FromHwnd(hwnd);
        src?.AddHook(OverlayWndProc);

        SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW);

        // Agar saat mengambil sampel backdrop untuk efek Glass, jendela Kala sendiri tidak ikut terfoto
        try { SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE); } catch { }
    }

    /// <summary>Memaksa jendela tetap berada di urutan Z paling atas (Topmost) tanpa mencuri fokus aplikasi aktif.</summary>
    public static void EnsureTopmost(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        if ((ex & WS_EX_TOPMOST) == 0)
        {
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TOPMOST | WS_EX_TOOLWINDOW));
        }

        SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING);
    }

    /// <summary>
    /// Dipanggil secara berkala (~110ms) untuk mendeteksi perpindahan aplikasi aktif (misal membuka Google Chrome,
    /// Explorer, atau klik taskbar) dan langsung menaikkan ulang Z-Order Kala ke paling atas.
    /// </summary>
    public static void KeepAboveAllApps(Window window)
    {
        var now = DateTime.Now;
        IntPtr fg = GetForegroundWindow();
        if (fg != _lastForegroundHwnd || now >= _nextForceTopmostAt)
        {
            _lastForegroundHwnd = fg;
            _nextForceTopmostAt = now.AddSeconds(1.2);
            EnsureTopmost(window);
        }
    }

    private static IntPtr OverlayWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && lParam != IntPtr.Zero)
        {
            try
            {
                var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                if ((wp.flags & SWP_NOZORDER) == 0 && wp.hwndInsertAfter != HWND_TOPMOST)
                {
                    wp.hwndInsertAfter = HWND_TOPMOST;
                    Marshal.StructureToPtr(wp, lParam, false);
                }
            }
            catch { }
        }
        else if (msg == WM_ACTIVATEAPP || msg == WM_DISPLAYCHANGE)
        {
            SetWindowPos(
                hwnd,
                HWND_TOPMOST,
                0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING);
        }

        return IntPtr.Zero;
    }

    /// <summary>Mengizinkan jendela menerima input keyboard (saat mengetik tugas To-Do), sambil tetap menjaga status Topmost.</summary>
    public static void AllowKeyboardFocus(Window window, bool allow)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        if (allow)
        {
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr((ex | WS_EX_TOPMOST | WS_EX_TOOLWINDOW) & ~WS_EX_NOACTIVATE));
            EnsureTopmost(window);
            SetForegroundWindow(hwnd);
        }
        else
        {
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
            EnsureTopmost(window);
        }
    }

    private static readonly object BackdropLock = new();
    private static Drawing.Bitmap? _reusableCaptureBmp;
    private static Drawing.Bitmap? _reusableSmallBmp;
    private static byte[]? _reusablePixelBuf;
    private static byte[]? _reusableBlurTempBuf;

    /// <summary>
    /// Mengambil sampel area layar di belakang notch di background thread dengan buffer yang di-reuse (Zero-GC Churn),
    /// lengkap dengan pendeteksi perubahan piksel (hash), Apple Vibrancy (boost saturasi), dan 3-pass Gaussian Box Blur.
    /// </summary>
    public static bool TryCaptureBackdropPixels(
        int screenX,
        int screenY,
        int widthPx,
        int heightPx,
        ulong prevHash,
        out byte[]? pixels,
        out int smallW,
        out int smallH,
        out ulong newHash)
    {
        pixels = null;
        smallW = 0;
        smallH = 0;
        newHash = prevHash;

        if (widthPx <= 8 || heightPx <= 4) return false;

        lock (BackdropLock)
        {
            try
            {
                if (_reusableCaptureBmp == null || _reusableCaptureBmp.Width < widthPx || _reusableCaptureBmp.Height < heightPx)
                {
                    _reusableCaptureBmp?.Dispose();
                    int allocW = Math.Max(widthPx, 860);
                    int allocH = Math.Max(heightPx, 240);
                    _reusableCaptureBmp = new Drawing.Bitmap(allocW, allocH, Drawing.Imaging.PixelFormat.Format32bppPArgb);
                }

                using (var g = Drawing.Graphics.FromImage(_reusableCaptureBmp))
                {
                    g.CopyFromScreen(screenX, screenY, 0, 0, new Drawing.Size(widthPx, heightPx), Drawing.CopyPixelOperation.SourceCopy);
                }

                smallW = Math.Clamp(widthPx / 4, 24, 210);
                smallH = Math.Clamp(heightPx / 4, 10, 56);

                if (_reusableSmallBmp == null || _reusableSmallBmp.Width != smallW || _reusableSmallBmp.Height != smallH)
                {
                    _reusableSmallBmp?.Dispose();
                    _reusableSmallBmp = new Drawing.Bitmap(smallW, smallH, Drawing.Imaging.PixelFormat.Format32bppPArgb);
                }

                using (var g2 = Drawing.Graphics.FromImage(_reusableSmallBmp))
                {
                    g2.InterpolationMode = Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g2.DrawImage(
                        _reusableCaptureBmp,
                        new Drawing.Rectangle(0, 0, smallW, smallH),
                        new Drawing.Rectangle(0, 0, widthPx, heightPx),
                        Drawing.GraphicsUnit.Pixel);
                }

                int byteCount = smallW * smallH * 4;
                if (_reusablePixelBuf == null || _reusablePixelBuf.Length < byteCount)
                {
                    _reusablePixelBuf = new byte[byteCount];
                    _reusableBlurTempBuf = new byte[byteCount];
                }

                var rect = new Drawing.Rectangle(0, 0, smallW, smallH);
                var data = _reusableSmallBmp.LockBits(rect, Drawing.Imaging.ImageLockMode.ReadOnly, Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try
                {
                    int stride = Math.Abs(data.Stride);
                    if (stride == smallW * 4)
                    {
                        Marshal.Copy(data.Scan0, _reusablePixelBuf, 0, byteCount);
                    }
                    else
                    {
                        for (int y = 0; y < smallH; y++)
                        {
                            Marshal.Copy(data.Scan0 + y * stride, _reusablePixelBuf, y * smallW * 4, smallW * 4);
                        }
                    }
                }
                finally
                {
                    _reusableSmallBmp.UnlockBits(data);
                }

                // Cek apakah latar layar di belakang notch berubah; jika sama persis, hemat CPU & GPU (skip update)
                newHash = ComputeFastPixelHash(_reusablePixelBuf, byteCount, smallW, smallH);
                if (prevHash != 0 && newHash == prevHash)
                {
                    return false;
                }

                BoostVibrancyInPlace(_reusablePixelBuf, byteCount, 1.38f);
                // 3-pass separable box blur pada resolusi 1/4 setara dengan Gaussian Blur ~16-18px tanpa beban shader per-frame di WPF
                BlurSeparableInPlace(_reusablePixelBuf, _reusableBlurTempBuf!, smallW, smallH, radius: 4);
                BlurSeparableInPlace(_reusablePixelBuf, _reusableBlurTempBuf!, smallW, smallH, radius: 3);

                pixels = _reusablePixelBuf;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private static ulong ComputeFastPixelHash(byte[] buf, int length, int w, int h)
    {
        ulong hash = 14695981039346656037UL;
        int step = Math.Max(4, (length / 256) & ~3);
        for (int i = 0; i < length; i += step)
        {
            hash ^= buf[i];
            hash *= 1099511628211UL;
        }
        hash ^= (ulong)((w << 16) | h);
        hash *= 1099511628211UL;
        return hash;
    }

    private static void BoostVibrancyInPlace(byte[] buf, int bytes, float saturation)
    {
        for (int i = 0; i < bytes; i += 4)
        {
            float b = buf[i];
            float g = buf[i + 1];
            float r = buf[i + 2];

            float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            r = luma + (r - luma) * saturation;
            g = luma + (g - luma) * saturation;
            b = luma + (b - luma) * saturation;

            buf[i]     = (byte)Math.Clamp((int)b, 0, 255);
            buf[i + 1] = (byte)Math.Clamp((int)g, 0, 255);
            buf[i + 2] = (byte)Math.Clamp((int)r, 0, 255);
            buf[i + 3] = 255;
        }
    }

    private static void BlurSeparableInPlace(byte[] src, byte[] tmp, int w, int h, int radius)
    {
        int diam = radius * 2 + 1;

        // Horizontal pass: src -> tmp
        for (int y = 0; y < h; y++)
        {
            int rowOffset = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int sumB = 0, sumG = 0, sumR = 0;
                for (int k = -radius; k <= radius; k++)
                {
                    int sx = Math.Clamp(x + k, 0, w - 1);
                    int idx = rowOffset + sx * 4;
                    sumB += src[idx];
                    sumG += src[idx + 1];
                    sumR += src[idx + 2];
                }
                int outIdx = rowOffset + x * 4;
                tmp[outIdx]     = (byte)(sumB / diam);
                tmp[outIdx + 1] = (byte)(sumG / diam);
                tmp[outIdx + 2] = (byte)(sumR / diam);
                tmp[outIdx + 3] = 255;
            }
        }

        // Vertical pass: tmp -> src
        int stride = w * 4;
        for (int y = 0; y < h; y++)
        {
            int rowOffset = y * stride;
            for (int x = 0; x < w; x++)
            {
                int sumB = 0, sumG = 0, sumR = 0;
                int colOffset = x * 4;
                for (int k = -radius; k <= radius; k++)
                {
                    int sy = Math.Clamp(y + k, 0, h - 1);
                    int idx = sy * stride + colOffset;
                    sumB += tmp[idx];
                    sumG += tmp[idx + 1];
                    sumR += tmp[idx + 2];
                }
                int outIdx = rowOffset + colOffset;
                src[outIdx]     = (byte)(sumB / diam);
                src[outIdx + 1] = (byte)(sumG / diam);
                src[outIdx + 2] = (byte)(sumR / diam);
                src[outIdx + 3] = 255;
            }
        }
    }
}
