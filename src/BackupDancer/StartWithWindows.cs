using Microsoft.Win32;

namespace BackupDancer;

// The per-user Run key. Kept there rather than in settings so it can't disagree with Windows.
internal static class StartWithWindows
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "BackupDancer";
    // The entry from before the app was renamed.
    private const string OldName = "BackupToGoogleDrive";

    // The app's own exe, not ProcessPath: under the debugger that's dotnet.exe.
    private static string Command => $"\"{Path.Combine(AppContext.BaseDirectory, "BackupDancer.exe")}\" --tray";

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

    // The app folder may have moved since the entry was written. Not from a debug build, or every
    // F5 would point Windows at the build folder.
    public static void Refresh()
    {
#if !DEBUG
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (key?.GetValue(OldName) is string)
        {
            key.SetValue(Name, Command);
            key.DeleteValue(OldName, false);
        }
        if (key?.GetValue(Name) is string current && current != Command) key.SetValue(Name, Command);
#endif
    }
}
