using System;
using Microsoft.Win32;

namespace Kala;

/// <summary>Mengatur agar Kala otomatis berjalan saat login Windows (HKCU\...\Run).</summary>
internal static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Kala";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) != null;
        }
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
            {
                string procPath = Environment.ProcessPath ?? "";
                if (procPath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                {
                    string dllPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Kala.dll");
                    key.SetValue(ValueName, $"\"{procPath}\" \"{dllPath}\"");
                }
                else
                {
                    key.SetValue(ValueName, $"\"{procPath}\"");
                }
            }
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Abaikan; tidak kritis.
        }
    }
}
