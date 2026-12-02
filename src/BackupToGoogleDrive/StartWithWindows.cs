using Microsoft.Win32;

namespace BackupToGoogleDrive;

// The per-user Run key. Kept there rather than in settings so it can't disagree with Windows.
internal static class StartWithWindows
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "BackupToGoogleDrive";

    private static string Command => $"\"{Environment.ProcessPath}\" --tray";

    public static bool IsOn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) is string;
        }
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(Name, Command);
        else key.DeleteValue(Name, false);
    }

    // The app folder may have moved since the entry was written.
    public static void Refresh()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (key?.GetValue(Name) is string current && current != Command) key.SetValue(Name, Command);
    }
}
