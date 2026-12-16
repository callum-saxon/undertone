using Microsoft.Win32;

namespace Undertone.Desktop.Platform;

/// <summary>Starting Undertone when you sign in to Windows (the Run key in your user's registry).</summary>
internal static class StartWithWindows
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "Undertone";

    public static bool IsOn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) is string path && path.Contains(Environment.ProcessPath ?? "Undertone.exe", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on && Environment.ProcessPath is { } path)
        {
            key.SetValue(Name, $"\"{path}\" --background");
        }
        else
        {
            key.DeleteValue(Name, throwOnMissingValue: false);
        }
    }
}
