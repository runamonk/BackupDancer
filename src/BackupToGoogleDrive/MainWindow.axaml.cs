using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive;

public partial class MainWindow : Window
{
    private const int KeptLines = 500;
    private readonly SyncService _sync = null!;
    private readonly ThemeCatalog _themes = new(AppSettings.Folder);
    private AppSettings _settings = AppSettings.Read();
    private readonly ObservableCollection<string> _activity = [];
    private readonly Dictionary<string, (TextBlock Status, Button Allow)> _rows = [];
    private bool _quitting;
    private Func<Task>? _noticeAction;
    // Which notice is showing, so fixing the account only clears the account notice.
    private string? _noticeKind;

    internal event Action? OverallChanged;
    internal bool Paused => _settings.Paused;
    internal string OverallStatus { get; private set; } = "Starting…";

    // Avalonia's runtime XAML loader needs a public parameterless constructor.
    public MainWindow()
    {
        InitializeComponent();
    }

    internal MainWindow(SyncService sync) : this()
    {
        _sync = sync;
        ActivityList.ItemsSource = _activity;
        string? themeError = null;
        try { _themes.Reload(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        { themeError = "themes.json could not be read, so the built-in themes are used. " + e.Message; }
        ApplyTheme();
        Opened += (_, _) =>
        {
            AppThemes.ApplyTitleBar(this, _themes.Resolve(_settings));
            if (themeError != null) ShowNotice(themeError);
        };
        RestorePlacement();
        // Closing only hides; the tray's Quit really quits.
        Closing += (_, e) =>
        {
            if (_quitting) return;
            e.Cancel = true;
            SavePlacement();
            Hide();
        };
        _sync.StatusChanged += _ => RefreshStatus();
        _sync.AccountChanged += RefreshAccount;
        _sync.Logged += line =>
        {
            _activity.Insert(0, line.ToString());
            if (_activity.Count > KeptLines) _activity.RemoveAt(_activity.Count - 1);
        };
        foreach (var line in _sync.Log) _activity.Insert(0, line.ToString());
        BuildFolderRows();
        UpdatePauseButton();
    }

    internal async Task StartAsync()
    {
        try { StartWithWindows.Refresh(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Trace.TraceWarning(e.Message); }
        await Run(() => _sync.StartAsync(_settings));
        RefreshStatus();
    }

    internal void Quit()
    {
        _quitting = true;
        SavePlacement();
        Close();
    }

    internal void SyncNow()
    {
        foreach (var mirror in _sync.Mirrors.Values) mirror.SyncNow();
    }

    internal async Task TogglePauseAsync()
    {
        Save(_settings with { Paused = !_settings.Paused });
        UpdatePauseButton();
        await Run(() => _settings.Paused ? _sync.StopAsync() : _sync.StartAsync(_settings));
        RefreshStatus();
    }

    private async void Pause_Click(object? sender, RoutedEventArgs e) => await TogglePauseAsync();

    private void UpdatePauseButton()
    {
        var tip = _settings.Paused ? "Resume syncing" : "Pause syncing";
        ToolTip.SetTip(PauseButton, tip);
        Avalonia.Automation.AutomationProperties.SetName(PauseButton, tip);
        PauseIcon.Data = Geometry.Parse(_settings.Paused ? "M 6,3 L 17,10 L 6,17 Z" : "M 7,4 L 7,16 M 13,4 L 13,16");
    }

    private void Save(AppSettings settings)
    {
        _settings = settings;
        try { _settings.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowNotice("Could not save settings: " + e.Message); }
    }

    private async Task RestartSync() => await Run(() => _sync.StartAsync(_settings));

    private void BuildFolderRows()
    {
        FolderList.Children.Clear();
        _rows.Clear();
        var folders = _settings.Folders ?? [];
        if (folders.Length == 0)
        {
            FolderList.Children.Add(new TextBlock
            {
                Text = "No folders yet. Add one, such as your Syncthing folder, and everything in it is copied to OneDrive.",
                TextWrapping = TextWrapping.Wrap, Opacity = 0.65, Margin = new Thickness(0, 6)
            });
            RefreshStatus();
            return;
        }
        foreach (var pair in folders)
        {
            var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
            var allow = new Button { Content = "Allow deletes", Classes = { "action" }, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(allow, "More files were deleted at once than Settings allows without asking.");
            allow.Click += async (_, _) => await Run(() => AllowDeletes(pair));
            var sync = new Button { Content = "Sync now", Classes = { "action", "quiet" }, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(sync, "Compare the whole folder with OneDrive now");
            sync.Click += (_, _) => { if (_sync.Mirrors.TryGetValue(pair.Id, out var mirror)) mirror.SyncNow(); };
            var more = new Button { Content = "⋯", Classes = { "action", "quiet" }, VerticalAlignment = VerticalAlignment.Center };
            Avalonia.Automation.AutomationProperties.SetName(more, "More");
            more.Flyout = FolderMenu(pair);

            var text = new StackPanel { Spacing = 2, Children =
            {
                new TextBlock { Text = pair.LocalPath, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = "OneDrive › " + DrivePath(pair), FontSize = 12, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis },
                status
            }};
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { allow, sync, more } };
            Grid.SetColumn(buttons, 1);
            var row = new Border
            {
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10),
                Child = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12, Children = { text, buttons } }
            };
            row.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AppLineBrush"));
            FolderList.Children.Add(row);
            _rows[pair.Id] = (status, allow);
        }
        RefreshStatus();
    }

    private MenuFlyout FolderMenu(FolderPair pair)
    {
        var menu = new MenuFlyout();
        void Item(string header, Func<Task> action)
        {
            var item = new MenuItem { Header = header };
            item.Click += async (_, _) => await Run(action);
            menu.Items.Add(item);
        }
        Item(pair.Enabled ? "Pause this folder" : "Resume this folder", async () =>
        {
            Save(_settings with { Folders = (_settings.Folders ?? []).Select(p => p.Id == pair.Id ? p with { Enabled = !p.Enabled } : p).ToArray() });
            BuildFolderRows();
            await RestartSync();
        });
        Item("Open folder", () =>
        {
            Process.Start(new ProcessStartInfo(pair.LocalPath) { UseShellExecute = true });
            return Task.CompletedTask;
        });
        menu.Items.Add(new Separator());
        Item("Remove…", () => RemoveFolder(pair));
        return menu;
    }

    private async Task AllowDeletes(FolderPair pair)
    {
        if (!_sync.Mirrors.TryGetValue(pair.Id, out var mirror)) return;
        var count = mirror.Status.HeldDeletes;
        if (!await Confirm("Allow deletes",
            $"{count} {(count == 1 ? "file was" : "files were")} deleted from {pair.LocalPath}. Delete {(count == 1 ? "it" : "them")} from OneDrive too? " +
            "They go to OneDrive's recycle bin, where they can be restored for 30 days.\n\nIf this looks wrong, for example the folder's drive isn't plugged in, choose Cancel. Nothing is deleted until you allow it.",
            "Allow")) return;
        mirror.ApproveDeletes();
    }

    private async void AddFolder_Click(object? sender, RoutedEventArgs e) => await Run(async () =>
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder to copy to OneDrive" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is not { } chosen) return;
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosen));
        var folders = _settings.Folders ?? [];
        // One folder inside another would upload the same files twice.
        if (folders.FirstOrDefault(p => PathRules.IsSameOrDescendant(path, p.LocalPath) || PathRules.IsSameOrDescendant(p.LocalPath, path)) is { } overlap)
        {
            ShowNotice($"{path} overlaps {overlap.LocalPath}, which is already being copied. Pick a folder outside it.");
            return;
        }
        var defaultName = Path.GetFileName(path) is { Length: > 0 } name ? name : "Backup";
        var typed = await Prompt("Add folder",
            $"Where {path} goes in OneDrive. Use / for folders inside folders, such as Backups/Laptop/{defaultName}. " +
            "Folders that don't exist yet are created; ones that do are used as they are.", defaultName, "Add");
        if (typed == null) return;
        var driveName = string.Join("/", typed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (driveName.Length == 0) return;
        Save(_settings with { Folders = [.. folders, new FolderPair(Guid.NewGuid().ToString("N"), path, driveName)] });
        BuildFolderRows();
        await RestartSync();
    });

    private async Task RemoveFolder(FolderPair pair)
    {
        if (!await Confirm("Remove folder",
            $"Stop copying {pair.LocalPath} to OneDrive? Nothing is deleted: what's already in OneDrive › {DrivePath(pair)} stays there. " +
            "If you add the folder again later, everything is uploaded again over the top.", "Remove")) return;
        Save(_settings with { Folders = (_settings.Folders ?? []).Where(p => p.Id != pair.Id).ToArray() });
        BuildFolderRows();
        await _sync.StopAsync();
        _sync.Forget(pair.Id);
        await RestartSync();
    }

    private void RefreshStatus()
    {
        var folders = _settings.Folders ?? [];
        foreach (var pair in folders)
        {
            if (!_rows.TryGetValue(pair.Id, out var row)) continue;
            _sync.Mirrors.TryGetValue(pair.Id, out var mirror);
            var status = mirror?.Status;
            row.Status.Text = _settings.Paused ? "Paused"
                : !pair.Enabled ? "This folder is paused"
                : !_sync.SignedIn ? "Waiting for OneDrive sign-in"
                : status == null ? "Starting…"
                : status.State == MirrorState.Idle && status.LastSyncUtc is { } last ? $"{status.Text} · checked {last.ToLocalTime():t}"
                : status.Text;
            if (status?.State == MirrorState.Error) row.Status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppErrorBrush"));
            else row.Status.ClearValue(TextBlock.ForegroundProperty);
            row.Allow.IsVisible = status?.State == MirrorState.Held;
        }

        var states = _sync.Mirrors.Values.Select(m => m.Status).ToList();
        OverallStatus = _settings.Paused ? "Paused"
            : !_sync.SignedIn ? "Not signed in"
            : folders.Length == 0 ? "No folders yet"
            : states.Count(s => s.State == MirrorState.Error) is > 0 and var errors ? $"Problem with {errors} {(errors == 1 ? "folder" : "folders")}"
            : states.Any(s => s.State is MirrorState.Syncing or MirrorState.Starting) ? "Syncing…"
            : states.Any(s => s.State == MirrorState.Held) ? "Deletions waiting for you"
            : "Up to date";
        StatusText.Text = OverallStatus;

        if (states.Any(s => s.State == MirrorState.Error && s.Text == OneDriveAccount.SignInAgain))
            ShowNotice("Your OneDrive sign-in expired or was revoked. Sign in again to keep syncing.", "Sign in", SignIn, "account");
        OverallChanged?.Invoke();
    }

    private void RefreshAccount()
    {
        // The status on the right already says when nobody is signed in.
        AccountText.Text = _sync.AccountEmail ?? "";
        if (string.IsNullOrWhiteSpace(_settings.OneDriveClientId))
            ShowNotice("To get started, enter your app's client ID and sign in, in Settings.", "Settings", () => OpenSettings(SettingsDialog.Tab.OneDrive), "account");
        else if (!_sync.SignedIn)
            ShowNotice("Sign in to OneDrive to start syncing.", "Sign in", SignIn, "account");
        else if (_noticeKind == "account")
            Notice.IsVisible = false;
        RefreshStatus();
    }

    private async Task SignIn()
    {
        ShowNotice("Finish signing in in your browser…");
        await _sync.SignInAsync(_settings);
    }

    // From Settings: the client ID is kept first, since signing in needs it.
    private async Task SignIn(string clientId)
    {
        Save(_settings with { OneDriveClientId = clientId });
        await SignIn();
    }

    private Task SignOut() => _sync.SignOutAsync(_settings);

    private static string DrivePath(FolderPair pair) => pair.DriveName.Replace("/", " › ");

    private async void Settings_Click(object? sender, RoutedEventArgs e) => await Run(() => OpenSettings(SettingsDialog.Tab.General));

    private async Task OpenSettings(SettingsDialog.Tab tab)
    {
        var dialog = new SettingsDialog(_settings.Sync ?? new(), StartWithWindows.IsOn, _settings.OneDriveClientId, _sync, SignIn, SignOut, tab);
        var result = await ShowOwnedDialogAsync<SettingsDialog.Result?>(dialog);
        if (result == null) return;
        if (result.StartWithWindows != StartWithWindows.IsOn) StartWithWindows.Set(result.StartWithWindows);
        var clientChanged = result.ClientId != (_settings.OneDriveClientId ?? "");
        if (result.Sync == (_settings.Sync ?? new()) && !clientChanged) return;
        Save(_settings with { Sync = result.Sync, OneDriveClientId = result.ClientId });
        if (clientChanged) RefreshAccount();
        await RestartSync();
    }

    private void OpenLog_Click(object? sender, RoutedEventArgs e)
    {
        var log = Path.Combine(AppSettings.Folder, "activity.log");
        if (File.Exists(log)) Process.Start(new ProcessStartInfo(log) { UseShellExecute = true });
        else ShowNotice("Nothing has been logged yet.");
    }

    private void Theme_Click(object? sender, RoutedEventArgs e)
    {
        var active = _themes.Resolve(_settings);
        var menu = new MenuFlyout { Placement = PlacementMode.Top };
        // Disabled so it can't be picked, but in the theme's text color rather than the dim disabled one.
        var heading = new TextBlock { Text = "APPEARANCE" };
        heading.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppTextBrush"));
        menu.Items.Add(new MenuItem { Header = heading, IsEnabled = false });
        foreach (var theme in _themes.Themes)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,24"), Width = 230 };
            row.Children.Add(new TextBlock { Text = theme.Name == active.Name ? "●" : "○", Foreground = new SolidColorBrush(Color.Parse(theme.Accent)) });
            var label = new TextBlock { Text = theme.Name };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            var swatch = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(Color.Parse(theme.Swatch ?? theme.Accent)) };
            swatch.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AppLineBrush"));
            Grid.SetColumn(swatch, 2);
            row.Children.Add(swatch);
            var item = new MenuItem { Header = row };
            item.Click += (_, _) =>
            {
                Save(_settings with { ColorTheme = theme.Name, DarkTheme = theme.Dark });
                ApplyTheme();
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var open = new MenuItem { Header = "Open themes file" };
        open.Click += async (_, _) => await Run(() =>
        {
            _themes.EnsureFile();
            Process.Start(new ProcessStartInfo(_themes.FilePath) { UseShellExecute = true });
            return Task.CompletedTask;
        });
        menu.Items.Add(open);
        var reload = new MenuItem { Header = "Reload themes" };
        reload.Click += async (_, _) => await Run(() =>
        {
            _themes.Reload();
            ApplyTheme();
            return Task.CompletedTask;
        });
        menu.Items.Add(reload);
        AppearanceButton.Flyout = menu;
        menu.ShowAt(AppearanceButton);
    }

    private void ApplyTheme()
    {
        var theme = _themes.Resolve(_settings);
        AppThemes.Apply(theme);
        AppThemes.ApplyTitleBar(this, theme);
    }

    private void RestorePlacement()
    {
        if (_settings.WindowWidth is { } width && _settings.WindowHeight is { } height)
        {
            Width = Math.Max(MinWidth, width);
            Height = Math.Max(MinHeight, height);
        }
        // Only if that spot is still on a screen; monitors come and go.
        if (_settings.WindowX is { } x && _settings.WindowY is { } y && Screens.All.Any(s => s.WorkingArea.Contains(new PixelPoint(x + 40, y + 20))))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(x, y);
        }
    }

    private void SavePlacement()
    {
        if (!IsVisible || WindowState != WindowState.Normal) return;
        Save(AppSettings.Read() with { WindowX = Position.X, WindowY = Position.Y, WindowWidth = Width, WindowHeight = Height });
    }

    private void ShowNotice(string text, string? action = null, Func<Task>? onAction = null, string? kind = null)
    {
        NoticeText.Text = text;
        NoticeAction.Content = action;
        NoticeAction.IsVisible = action != null;
        _noticeAction = onAction;
        _noticeKind = kind;
        Notice.IsVisible = true;
    }

    private void Dismiss_Click(object? sender, RoutedEventArgs e) => Notice.IsVisible = false;

    private async void NoticeAction_Click(object? sender, RoutedEventArgs e)
    {
        if (_noticeAction is not { } action) return;
        Notice.IsVisible = false;
        await Run(action);
    }

    private async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { ShowNotice(e.Message); }
    }

    // Dialogs need a visible owner; the window may be hidden in the tray.
    private async Task<T> ShowOwnedDialogAsync<T>(Window dialog)
    {
        if (!IsVisible) (Application.Current as App)?.ShowWindow();
        return await dialog.ShowDialog<T>(this);
    }

    private async Task<string?> Prompt(string title, string description, string initial, string action)
    {
        var input = new TextBox { Text = initial, CornerRadius = new CornerRadius(6) };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        error.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppErrorBrush"));
        var dialog = Dialog(title);
        var accept = new Button { Content = action, Classes = { "action", "primary" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "action", "quiet" } };
        void Submit()
        {
            var value = input.Text?.Trim() ?? "";
            if (value.Length == 0) error.Text = "Enter a name.";
            else dialog.Close(value);
        }
        accept.Click += (_, _) => Submit();
        cancel.Click += (_, _) => dialog.Close(null);
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) Submit(); };
        dialog.Content = new StackPanel { Margin = new Thickness(26), Spacing = 16, Children =
        {
            new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeight.SemiBold },
            new TextBlock { Text = description, Opacity = 0.65, TextWrapping = TextWrapping.Wrap }, input, error,
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, accept } }
        }};
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        return await ShowOwnedDialogAsync<string?>(dialog);
    }

    private async Task<bool> Confirm(string title, string description, string action)
    {
        var dialog = Dialog(title);
        var accept = new Button { Content = action, Classes = { "action" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "action", "quiet" } };
        accept.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(26), Spacing = 20, Children =
        {
            new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeight.SemiBold },
            new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap },
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, accept } }
        }};
        return await ShowOwnedDialogAsync<bool>(dialog);
    }

    private static Window Dialog(string title)
    {
        var dialog = new Window
        {
            Title = title, Width = 450, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        dialog.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            dialog.Close(); // Default result: null for prompts, false for confirmations.
        }, RoutingStrategies.Tunnel);
        return dialog;
    }
}
