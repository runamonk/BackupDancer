using Avalonia;
using Avalonia.Threading;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace BackupToGoogleDrive;

class Program
{
    // Per user, so two people signed in to one computer each get their own copy.
    private static readonly string InstanceName = "BackupToGoogleDrive-" + Environment.UserName;

    // It always starts hidden once it's set up. --tray (how Windows starts it at sign-in) keeps it
    // hidden even when it isn't, so a signed-out app doesn't pop up at every sign-in.
    public static bool StartInTray { get; private set; }
    // --show is how the updater restarts it when its window was open.
    public static bool StartShown { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        StartInTray = args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        StartShown = args.Contains("--show", StringComparer.OrdinalIgnoreCase);
        // Two copies would both send the same changes, so there is only ever one.
        using var running = new Mutex(false, InstanceName, out var first);
        if (!first)
        {
            ShowOpenCopy();
            return;
        }
        ListenForCopies();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static void ShowOpenCopy()
    {
        try
        {
            // Lets the open copy take the foreground; Windows only allows that with this process's say-so.
            AllowSetForegroundWindow(-1);
            using var pipe = new NamedPipeClientStream(".", InstanceName, PipeDirection.Out);
            // Connecting is the whole message.
            pipe.Connect(2000);
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { }
    }

    private static void ListenForCopies() => new Thread(() =>
    {
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(InstanceName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                pipe.WaitForConnection();
                Dispatcher.UIThread.Post(() => (Application.Current as App)?.ShowWindow());
            }
            catch (IOException) { return; }
        }
    }) { IsBackground = true }.Start();

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
