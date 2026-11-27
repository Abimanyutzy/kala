using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace Kala.Services;

/// <summary>
/// Utilitas untuk fitur File Shelf (Drag & Drop): ekstraksi ikon asli Windows,
/// format ukuran file, dan pembuka lokasi file di Windows Explorer.
/// </summary>
public static class FileShelfService
{
    private static readonly ConcurrentDictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    public static bool IsDirectory(string path) => Directory.Exists(path);

    public static string GetDisplayName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "File";
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    public static string GetMetaLabel(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                return "Folder";
            }
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                string ext = info.Extension.TrimStart('.').ToUpperInvariant();
                string size = FormatBytes(info.Length);
                return string.IsNullOrWhiteSpace(ext) ? size : $"{ext} · {size}";
            }
        }
        catch { }
        return "Tidak ditemukan";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.0} MB";
        double gb = mb / 1024.0;
        return $"{gb:0.00} GB";
    }

    public static ImageSource? GetFileIcon(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (IconCache.TryGetValue(path, out var cached)) return cached;

        try
        {
            if (!File.Exists(path)) return null;
            using var icon = Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon == null) return null;

            using var bmp = icon.ToBitmap();
            IntPtr hBitmap = bmp.GetHbitmap();
            try
            {
                var src = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                if (IconCache.Count >= 40) IconCache.Clear();
                IconCache[path] = src;
                return src;
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }
        catch
        {
            return null;
        }
    }

    public static void OpenFileOrFolder(string path)
    {
        try
        {
            if (!Exists(path)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void RevealInExplorer(string path)
    {
        try
        {
            if (!Exists(path)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }
}
