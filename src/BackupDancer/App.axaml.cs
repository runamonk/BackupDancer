using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace BackupDancer;

public partial class App : Application
{
    private SyncService? _sync;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private NativeMenuItem? _pauseItem;
    private NativeMenuItem? _syncItem;
    private TrayIcons? _icons;
    private readonly DispatcherTimer _spin = new() { Interval = TimeSpan.FromMilliseconds(125) };
    private int _frame;
    private TrayMood _mood;
    private DateTime _doneUntilUtc;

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
            // Lives in the tray; opening it again (or clicking the icon) shows the window.
            if (Program.StartShown || !Program.StartInTray && _window.NeedsSetup) _window.Show();
            _ = _window.StartAsync();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void BuildTray()
    {
        var open = new NativeMenuItem("Open");
        open.Click += (_, _) => ShowWindow();
        var settings = new NativeMenuItem("Settings…");
        settings.Click += async (_, _) => { if (_window != null) await _window.OpenSettingsAsync(); };
        _syncItem = new NativeMenuItem("Sync now");
        _syncItem.Click += (_, _) => _window?.SyncNow();
        _pauseItem = new NativeMenuItem("Pause syncing");
        _pauseItem.Click += async (_, _) => { if (_window != null) await _window.TogglePauseAsync(); };
        var update = new NativeMenuItem("Check for updates");
        update.Click += async (_, _) =>
        {
            // The answer shows in the window.
            ShowWindow();
            if (_window != null) await _window.CheckForAppUpdateNow();
        };
        var quit = new NativeMenuItem("Quit");
        quit.Click += async (_, _) => await QuitAsync();

        _icons = new TrayIcons();
        _tray = new TrayIcon
        {
            Icon = _icons.Get(TrayMood.Idle),
            ToolTipText = "Backup Dancer",
            Menu = new NativeMenu { Items = { open, settings, new NativeMenuItemSeparator(), _syncItem, _pauseItem, new NativeMenuItemSeparator(), update, quit } }
        };
        _tray.Clicked += (_, _) => ShowWindow();
        TrayIcon.SetIcons(this, [_tray]);
        _spin.Tick += (_, _) => { _frame++; ShowIcon(); };
    }

    // Spins while syncing; a green tick for a few seconds when it's done.
    private void ShowIcon()
    {
        if (_tray == null || _icons == null) return;
        var mood = _mood == TrayMood.Idle && DateTime.UtcNow < _doneUntilUtc ? TrayMood.Done : _mood;
        _tray.Icon = _icons.Get(mood, _frame);
        _spin.IsEnabled = mood is TrayMood.Syncing or TrayMood.Done;
    }

    private void UpdateTray()
    {
        if (_tray == null || _window == null) return;
        // Windows cuts tray tooltips off at 127 characters.
        var text = "Backup Dancer\n" + _window.OverallStatus;
        _tray.ToolTipText = text.Length > 127 ? text[..126] + "…" : text;
        _pauseItem!.Header = _window.Paused ? "Resume syncing" : "Pause syncing";
        _syncItem!.Header = _window.Mood == TrayMood.Error ? "Retry now" : "Sync now";
        if (_window.Mood == _mood) return;
        if (_mood == TrayMood.Syncing && _window.Mood == TrayMood.Idle) _doneUntilUtc = DateTime.UtcNow.AddSeconds(4);
        _mood = _window.Mood;
        ShowIcon();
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
        _spin.Stop();
        if (_tray != null) _tray.IsVisible = false;
        _window?.Quit();
        if (_sync != null) await _sync.DisposeAsync();
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
