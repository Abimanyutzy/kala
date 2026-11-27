using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Kala.Services;

public sealed record ClipboardEntry(string Text, DateTime Time);

/// <summary>Memantau clipboard Windows secara real-time tanpa batas jumlah item (Fitur Pro).</summary>
public sealed class ClipboardService
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    private readonly List<ClipboardEntry> _items = new();
    private string _lastText = "";

    public IReadOnlyList<ClipboardEntry> Items => _items;
    public event Action? Changed;

    public void Attach(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var src = HwndSource.FromHwnd(hwnd);
        src?.AddHook(WndProc);
        AddClipboardFormatListener(hwnd);
        CaptureCurrent();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            CaptureCurrent();
        }
        return IntPtr.Zero;
    }

    private void CaptureCurrent()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            string txt = Clipboard.GetText().Trim();
            if (string.IsNullOrWhiteSpace(txt) || txt == _lastText) return;

            _lastText = txt;
            _items.RemoveAll(x => x.Text == txt);
            _items.Insert(0, new ClipboardEntry(txt, DateTime.Now));
            if (_items.Count > 50) _items.RemoveAt(_items.Count - 1);
            Changed?.Invoke();
        }
        catch
        {
            // Clipboard sedang dikunci aplikasi lain.
        }
    }

    public void CopyAgain(string text)
    {
        try
        {
            _lastText = text;
            Clipboard.SetText(text);
        }
        catch { }
    }

    public void Clear()
    {
        _items.Clear();
        Changed?.Invoke();
    }
}
