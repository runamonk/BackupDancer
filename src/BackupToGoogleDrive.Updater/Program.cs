using System.Diagnostics;
using System.Runtime.InteropServices;
using BackupToGoogleDrive.Core;

// Installs a downloaded update once Backup to Google Drive has closed, then starts it again.
// The app runs this from a temp copy, so nothing in the app folder is in use.
const uint OkCancel = 1, Warning = 0x30, Information = 0x40;
const int ClickedOk = 1;

var options = new Dictionary<string, string>();
for (var i = 0; i + 1 < args.Length; i += 2) options[args[i]] = args[i + 1];
if (!options.TryGetValue("--pid", out var pid) || !options.TryGetValue("--zip", out var zip) ||
    !options.TryGetValue("--app", out var app) || !options.TryGetValue("--from", out var from))
{
    MessageBoxW(0, "Backup to Google Drive updates itself; there's no need to run this.", "Backup to Google Drive", Information);
    return 1;
}
var exe = Path.GetFullPath(Path.Combine(app, "BackupToGoogleDrive.exe"));
// Comes back the way it was: in the tray, or with its window open.
var tray = options.TryGetValue("--tray", out var t) && t == "1";

try
{
    try
    {
        using var closing = Process.GetProcessById(int.Parse(pid));
        closing.WaitForExit(TimeSpan.FromMinutes(1));
    }
    catch (ArgumentException) { } // Already closed.
    while (IsRunning(exe))
        if (MessageBoxW(0, "Quit Backup to Google Drive (right-click its tray icon) to finish updating, then click OK.", "Backup to Google Drive update", OkCancel | Information) != ClickedOk)
            return 0;
    UpdateInstaller.Install(zip, app, from);
}
catch (Exception e)
{
    MessageBoxW(0, "Backup to Google Drive could not be updated.\n\n" + e.Message, "Backup to Google Drive update", Warning);
}

try
{
    var start = new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = app };
    start.ArgumentList.Add(tray ? "--tray" : "--show");
    Process.Start(start);
}
catch (Exception e) { MessageBoxW(0, "Backup to Google Drive could not be started.\n\n" + e.Message, "Backup to Google Drive update", Warning); }
return 0;

static bool IsRunning(string exe)
{
    foreach (var process in Process.GetProcessesByName("BackupToGoogleDrive"))
        using (process)
        {
            try
            {
                if (string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } // Exited or not ours.
        }
    return false;
}

[DllImport("user32.dll", CharSet = CharSet.Unicode)]
static extern int MessageBoxW(nint owner, string text, string caption, uint type);
