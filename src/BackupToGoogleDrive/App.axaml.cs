using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;

namespace BackupToGoogleDrive;

public partial class App : Application
{
    private SyncService? _sync;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private NativeMenuItem? _pauseItem;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
        {
            _sync = new SyncService();
            _window = new MainWindow(_sync);
            _window.OverallChanged += UpdateTray;
            BuildTray();
            if (!Program.StartInTray) _window.Show();
            _ = _window.StartAsync();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void BuildTray()
    {
        var open = new NativeMenuItem("Open");
        open.Click += (_, _) => ShowWindow();
        var syncNow = new NativeMenuItem("Sync now");
        syncNow.Click += (_, _) => _window?.SyncNow();
        _pauseItem = new NativeMenuItem("Pause syncing");
        _pauseItem.Click += async (_, _) => { if (_window != null) await _window.TogglePauseAsync(); };
        var quit = new NativeMenuItem("Quit");
        quit.Click += async (_, _) => await QuitAsync();

        using var icon = AssetLoader.Open(new Uri("avares://BackupToGoogleDrive/Assets/BackupToGoogleDrive.ico"));
        _tray = new TrayIcon
        {
            Icon = new WindowIcon(icon),
            ToolTipText = "Backup to Google Drive",
            Menu = new NativeMenu { Items = { open, new NativeMenuItemSeparator(), syncNow, _pauseItem, new NativeMenuItemSeparator(), quit } }
        };
        _tray.Clicked += (_, _) => ShowWindow();
        TrayIcon.SetIcons(this, [_tray]);
    }

    private void UpdateTray()
    {
        if (_tray == null || _window == null) return;
        // Windows cuts tray tooltips off at 127 characters.
        var text = "Backup to Google Drive\n" + _window.OverallStatus;
        _tray.ToolTipText = text.Length > 127 ? text[..126] + "…" : text;
        _pauseItem!.Header = _window.Paused ? "Resume syncing" : "Pause syncing";
    }

    public void ShowWindow()
    {
        if (_window == null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public async Task QuitAsync()
    {
        if (_tray != null) _tray.IsVisible = false;
        _window?.Quit();
        if (_sync != null) await _sync.DisposeAsync();
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
