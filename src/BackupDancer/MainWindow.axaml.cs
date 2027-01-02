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
using BackupDancer.Core;

namespace BackupDancer;

public partial class MainWindow : Window
{
    private const int KeptLines = 500;
    private readonly SyncService _sync = null!;
    private readonly ThemeCatalog _themes = new(AppSettings.Folder);
    private AppSettings _settings = AppSettings.Read();
    private readonly ObservableCollection<string> _activity = [];
    private readonly Dictionary<string, Row> _rows = [];
    private sealed record Row(TextBlock Status, Button Allow, Button Sync, Button More, ProgressBar Bar, TextBlock Detail);
    private sealed record FolderChoice(string Local, string Drive, string[] Skipped, Destination To, JobSettings Job);
    private bool _quitting;
    private Func<Task>? _noticeAction;
    // Which notice is showing, so fixing the account only clears the account notice.
    private string? _noticeKind;

    internal event Action? OverallChanged;
    internal bool Paused => _settings.Paused;
    internal string OverallStatus { get; private set; } = "Starting…";
    internal TrayMood Mood { get; private set; } = TrayMood.Idle;
    // Nothing to do from the tray yet, so the window opens on start.
    internal bool NeedsSetup => !_sync.Account.HasClient && !_sync.KoofrSignedIn || (_settings.Folders ?? []).Length == 0;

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
        try { _themes.Reload(_settings.ColorTheme); }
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
        InitializeAppUpdates();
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
        if (_settings.Paused) _sync.StopCleanups();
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
                Text = "No folders yet. Add one, such as your Syncthing folder, and everything in it is copied to Google Drive or Koofr.",
                TextWrapping = TextWrapping.Wrap, Opacity = 0.65, Margin = new Thickness(0, 6)
            });
            RefreshStatus();
            return;
        }
        foreach (var pair in folders)
        {
            var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
            var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, MinHeight = 4, IsVisible = false, Margin = new Thickness(0, 4, 0, 0) };
            var detail = new TextBlock { FontSize = 11, Opacity = 0.65, IsVisible = false, TextTrimming = TextTrimming.CharacterEllipsis };
            var allow = new Button { Content = "Allow deletes", Classes = { "action" }, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(allow, "More files were deleted at once than Settings allows without asking.");
            allow.Click += async (_, _) => await Run(() => AllowDeletes(pair));
            var sync = new Button { Content = "Sync now", Classes = { "action", "quiet" }, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(sync, $"Compare the whole folder with {Place(pair.To)} now");
            // Also the Retry button when something went wrong.
            sync.Click += (_, _) => { if (_sync.Mirrors.TryGetValue(pair.Id, out var mirror)) mirror.SyncNow(); };
            var more = new Button { Content = "⋯", Classes = { "action", "quiet" }, VerticalAlignment = VerticalAlignment.Center };
            Avalonia.Automation.AutomationProperties.SetName(more, "More");
            more.Flyout = FolderMenu(pair);

            var text = new StackPanel { Spacing = 2, Children =
            {
                new TextBlock { Text = pair.LocalPath, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = DrivePath(pair) + LeftOut(pair), FontSize = 12, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis },
                status, bar, detail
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
            _rows[pair.Id] = new Row(status, allow, sync, more, bar, detail);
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
        Item("Edit…", () => EditFolder(pair));
        Item("Open folder", () =>
        {
            Process.Start(new ProcessStartInfo(pair.LocalPath) { UseShellExecute = true });
            return Task.CompletedTask;
        });
        // Koofr can't hold two things with the same name.
        if (pair.To == Destination.GoogleDrive) Item("Remove duplicates…", () => RemoveDuplicates(pair));
        menu.Items.Add(new Separator());
        Item("Remove…", () => RemoveFolder(pair));
        return menu;
    }

    private async Task AllowDeletes(FolderPair pair)
    {
        if (!_sync.Mirrors.TryGetValue(pair.Id, out var mirror)) return;
        var count = mirror.Status.HeldDeletes;
        if (!await Confirm("Allow deletes",
            $"{count} {(count == 1 ? "file was" : "files were")} deleted from {pair.LocalPath}. Delete {(count == 1 ? "it" : "them")} from {Place(pair.To)} too? " +
            $"They go to {Place(pair.To)}'s trash, where they can be restored{(pair.To == Destination.GoogleDrive ? " for 30 days" : "")}.\n\nIf this looks wrong, for example the folder's drive isn't plugged in, choose Cancel. Nothing is deleted until you allow it.",
            "Allow")) return;
        mirror.ApproveDeletes();
    }

    private async Task RemoveDuplicates(FolderPair pair)
    {
        if (!await Confirm("Remove duplicates",
            $"Check {DrivePath(pair)} for duplicates? Extra copies of identical files go to Google Drive's trash, where they can be restored for 30 days, " +
            "and folders with the same name are merged. Files with the same name but different contents are left alone.\n\n" +
            "This folder doesn't sync while it runs, and a big one can take a while.", "Remove duplicates")) return;
        try { await _sync.RemoveDuplicatesAsync(pair); }
        finally { await RestartSync(); }
    }

    private async void AddFolder_Click(object? sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (await PickFolder(this) is not { } path) return;
        var defaultName = Path.GetFileName(path) is { Length: > 0 } name ? name : "Backup";
        var to = !_sync.SignedIn && _sync.KoofrSignedIn ? Destination.Koofr : Destination.GoogleDrive;
        var choice = await FolderDialog("Add folder", "Add", path, defaultName, to, null);
        if (choice == null) return;
        Save(_settings with { Folders = [.. _settings.Folders ?? [], new FolderPair(Guid.NewGuid().ToString("N"), choice.Local, choice.Drive, Skipped: Stored(choice.Skipped), To: choice.To, Job: choice.Job)] });
        BuildFolderRows();
        await RestartSync();
    });

    private async Task EditFolder(FolderPair pair)
    {
        var choice = await FolderDialog("Edit folder", "Save", pair.LocalPath, pair.DriveName, pair.To, pair);
        if (choice == null) return;
        var switched = choice.To != pair.To;
        var moved = !switched && choice.Drive != pair.DriveName;
        var oldJob = pair.Job ?? new();
        if (!switched && !moved && choice.Local == pair.LocalPath && choice.Skipped.SequenceEqual(pair.Skipped ?? [], PathRules.Comparer)
            && choice.Job == (oldJob with { Excludes = choice.Job.Excludes })
            && (choice.Job.Excludes ?? []).SequenceEqual(oldJob.Excludes ?? [])) return;
        if (switched)
        {
            // A fresh start in the other service. The old copy stays where it is.
            await _sync.StopAsync();
            _sync.Forget(pair.Id);
        }
        if (moved)
        {
            ShowNotice($"Moving it in {Place(pair.To)}…");
            try { await _sync.MoveDestinationAsync(pair, choice.Drive); }
            catch
            {
                // Nothing is saved, so trying again starts from the same place.
                await RestartSync();
                throw;
            }
            Notice.IsVisible = false;
        }
        Save(_settings with { Folders = (_settings.Folders ?? []).Select(p => p.Id == pair.Id ? p with { LocalPath = choice.Local, DriveName = choice.Drive, Skipped = Stored(choice.Skipped), To = choice.To, Job = choice.Job } : p).ToArray() });
        BuildFolderRows();
        await RestartSync();
    }

    private static async Task<string?> PickFolder(TopLevel owner)
    {
        var picked = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder to back up" });
        return picked.FirstOrDefault()?.TryGetLocalPath() is { } chosen ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosen)) : null;
    }

    // One folder inside another would upload the same files twice.
    private string? Overlaps(string path, FolderPair? except) =>
        (_settings.Folders ?? []).Where(p => p.Id != except?.Id)
            .FirstOrDefault(p => PathRules.IsSameOrDescendant(path, p.LocalPath) || PathRules.IsSameOrDescendant(p.LocalPath, path)) is { } other
            ? $"That overlaps {other.LocalPath}, which is already being copied. Pick a folder outside it." : null;

    // Adding and editing a folder. Editing passes the folder being edited.
    private async Task<FolderChoice?> FolderDialog(string title, string action, string local, string drive, Destination to, FolderPair? editing)
    {
        var dialog = Dialog(title);
        dialog.Width = 560;
        var localBox = new TextBox { Text = local, CornerRadius = new CornerRadius(6) };
        var browse = new Button { Content = "Browse…", Classes = { "action", "quiet" } };
        var tree = new FolderTree { Height = 180 };
        var summary = new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, -4, 0, 0) };
        var ignored = new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = summary.Margin,
            Foreground = new SolidColorBrush(Color.Parse(_themes.Resolve(_settings).Dark ? "#FFBF55" : "#945000")) };
        tree.SummaryChanged += (text, filtered, uncheckedBytes) =>
        {
            summary.Text = text;
            ignored.Text = filtered + uncheckedBytes == 0 ? "" : $"{Size(filtered + uncheckedBytes)} ignored";
            ToolTip.SetTip(ignored, $"Ignored by filters: {Size(filtered)}\nUnchecked folders: {Size(uncheckedBytes)}");
        };
        var defaults = _settings.Sync ?? new();
        var editor = new JobEditor(editing == null ? defaults.NewJob() : editing.Job ?? new());
        Excludes Filters() => new(editor.Read().Resolve(defaults).ExcludePatterns);
        var refresh = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        editor.FiltersChanged += () => { refresh.Stop(); refresh.Start(); };
        refresh.Tick += (_, _) =>
        {
            refresh.Stop();
            if (tree.Root.Length > 0) tree.Load(tree.Root, tree.Skipped, Filters());
        };
        dialog.Closed += (_, _) => refresh.Stop();
        // A different folder starts with everything checked; going back to the saved one restores its choices.
        void LoadTree()
        {
            var path = localBox.Text?.Trim() ?? "";
            if (!Directory.Exists(path)) return;
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (PathRules.AreEqual(path, tree.Root)) return;
            tree.Load(path, editing != null && PathRules.AreEqual(path, editing.LocalPath) ? editing.Skipped ?? [] : [], Filters());
        }
        LoadTree();
        localBox.LostFocus += (_, _) => LoadTree();
        browse.Click += async (_, _) => { if (await PickFolder(dialog) is { } path) { localBox.Text = path; LoadTree(); } };
        Grid.SetColumn(browse, 1);
        var service = new ComboBox { ItemsSource = new[] { Place(Destination.GoogleDrive), Place(Destination.Koofr) }, SelectedIndex = (int)to, MinWidth = 160 };
        var driveBox = new TextBox { Text = drive, CornerRadius = new CornerRadius(6) };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        error.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppErrorBrush"));
        var accept = new Button { Content = action, Classes = { "action", "primary" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "action", "quiet" } };
        void Submit()
        {
            var path = localBox.Text?.Trim() ?? "";
            if (path.Length == 0 || !Directory.Exists(path)) { error.Text = "Pick a folder that exists on this computer."; return; }
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (Overlaps(path, editing) is { } overlap) { error.Text = overlap; return; }
            var target = string.Join("/", (driveBox.Text ?? "").Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            LoadTree();
            dialog.Close(new FolderChoice(path, target, [.. tree.Skipped], Chosen(), editor.Read()));
        }
        accept.Click += (_, _) => Submit();
        cancel.Click += (_, _) => dialog.Close(null);
        driveBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) Submit(); };
        TextBlock Label(string text) => new() { Text = text, FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, -6) };
        TextBlock Hint(string text) => new() { Text = text, FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap };
        Destination Chosen() => service.SelectedIndex == 1 ? Destination.Koofr : Destination.GoogleDrive;
        var whereLabel = Label("");
        var whereHint = Hint("");
        var editHint = Hint("");
        // The wording follows the service picked.
        void ShowService()
        {
            var chosen = Chosen();
            var top = TopOf(chosen);
            whereLabel.Text = $"WHERE IT GOES IN {Place(chosen).ToUpperInvariant()}";
            driveBox.PlaceholderText = $"Empty: straight into {top}";
            whereHint.Text = $"Use / for folders inside folders, such as Backups/Laptop/my.files. Leave it empty to put the files straight into {top}. " +
                (chosen == Destination.GoogleDrive
                    ? "Folders that don't exist yet are created; ones this app made before are reused. It can't see folders you made yourself."
                    : "Folders that don't exist yet are created; ones already there are used.");
            editHint.Text = editing == null ? "" : chosen != editing.To
                ? $"Switching to {Place(chosen)} uploads everything there again. What's already in {Place(editing.To)} stays where it is."
                : $"Changing where it goes moves what's already in {Place(chosen)}; nothing is uploaded again. Changing the folder on this " +
                  $"computer, or unchecking subfolders, makes {Place(chosen)} match: what's left out is deleted from it (to the trash, and big deletes still wait for you)." +
                  (chosen == Destination.Koofr ? " Move or rename it here, not on Koofr's website, or everything is uploaded again." : "");
        }
        service.SelectionChanged += (_, _) => ShowService();
        ShowService();
        var destination = new StackPanel { Spacing = 12, Children =
        {
            Label("BACK UP TO"), service, whereLabel, driveBox, whereHint
        }};
        if (editing != null) destination.Children.Add(editHint);
        var tabs = new TabControl { MinHeight = 295, Items =
        {
            new TabItem { Header = "Destination", Content = destination }, editor.Filters, editor.Schedule
        }};
        foreach (var tab in tabs.Items.OfType<TabItem>()) tab.FontSize = 16;
        var panel = new StackPanel { Margin = new Thickness(26, 20), Spacing = 12, Children =
        {
            new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeight.SemiBold },
            Label("FOLDER ON THIS COMPUTER"),
            new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { localBox, browse } },
            Label("SUBFOLDERS TO INCLUDE"),
            TreeBox(tree),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, Children = { summary, ignored } },
            Hint("Unchecked folders are left out, along with everything in them. New subfolders are included until you uncheck them."),
            tabs
        }};
        var footer = new StackPanel { Margin = new Thickness(26, 0, 26, 16), Spacing = 6, Children =
        {
            error, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, accept } }
        }};
        DockPanel.SetDock(footer, Dock.Bottom);
        dialog.MaxHeight = Math.Min(840, (Screens.ScreenFromWindow(this)?.WorkingArea.Height ?? 900) / RenderScaling - 60);
        dialog.Content = new DockPanel { Children = { footer, new ScrollViewer { Content = panel } } };
        dialog.Opened += (_, _) => { driveBox.Focus(); driveBox.SelectAll(); };
        return await ShowOwnedDialogAsync<FolderChoice?>(dialog);
    }

    private async Task RemoveFolder(FolderPair pair)
    {
        if (!await Confirm("Remove folder",
            $"Stop copying {pair.LocalPath} to {Place(pair.To)}? Nothing is deleted: what's already in {DrivePath(pair)} stays there. " +
            (pair.To == Destination.GoogleDrive
                ? "If you add the folder again later in the same place, files that haven't changed are recognised and not uploaded again. " +
                  "Changed ones are uploaded next to the old ones, because Google Drive allows duplicate names."
                : "If you add the folder again later in the same place, everything is uploaded again over the old copy."), "Remove")) return;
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
            var cleanup = _sync.Cleanup(pair.Id);
            row.Sync.IsEnabled = row.More.IsEnabled = cleanup == null;
            row.Status.Text = cleanup ?? (_settings.Paused ? "Paused"
                : !pair.Enabled ? "This folder is paused"
                : !SignedIn(pair.To) ? $"Waiting for {(pair.To == Destination.Koofr ? "Koofr" : "Google")} sign-in"
                : status == null ? "Starting…"
                : status.State == MirrorState.Idle && status.LastSyncUtc is { } last ? $"{status.Text} · checked {last.ToLocalTime():t}"
                : status.State == MirrorState.Error && status.RetryAtUtc is { } retry ? $"{status.Text} Trying again at {retry.ToLocalTime():t}."
                : status.Text);
            var error = status?.State == MirrorState.Error;
            if (error) row.Status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppErrorBrush"));
            else row.Status.ClearValue(TextBlock.ForegroundProperty);
            row.Allow.IsVisible = status?.State == MirrorState.Held;
            row.Sync.Content = error ? "Retry" : "Sync now";
            var progress = status?.State == MirrorState.Syncing ? status.Progress : null;
            row.Bar.IsVisible = row.Detail.IsVisible = progress != null;
            if (progress != null)
            {
                row.Bar.Value = progress.Fraction;
                var now = DateTime.UtcNow;
                var left = TimeLeft(progress.Remaining(now), " · ");
                var rate = progress.UploadBytesPerSecond(now) is { } bytesPerSecond ? $" · {Size(bytesPerSecond)}/s avg" : "";
                row.Detail.Text = progress.MakingFolders
                    ? $"Creating folders: {progress.FoldersDone:N0} of {progress.FoldersTotal:N0}" +
                      (progress.FilesTotal > 0 ? $" · then {progress.FilesTotal:N0} {(progress.FilesTotal == 1 ? "file" : "files")} ({Size(progress.BytesTotal)})" : "") + left
                    : $"{progress.FilesDone:N0} of {progress.FilesTotal:N0} {(progress.FilesTotal == 1 ? "file" : "files")} · " +
                      $"{Size(progress.BytesDone)} of {Size(progress.BytesTotal)}" + rate + left;
            }
        }

        var states = _sync.Mirrors.Values.Select(m => m.Status).ToList();
        var waiting = folders.Any(p => p.Enabled && !SignedIn(p.To));
        OverallStatus = _sync.Cleaning ? "Removing duplicates…"
            : _settings.Paused ? "Paused"
            : waiting || folders.Length == 0 && !_sync.SignedIn && !_sync.KoofrSignedIn ? "Not signed in"
            : folders.Length == 0 ? "No folders yet"
            : states.Count(s => s.State == MirrorState.Error) is > 0 and var errors ? $"Problem with {errors} {(errors == 1 ? "folder" : "folders")}"
            : states.Any(s => s.State is MirrorState.Syncing or MirrorState.Starting) ? "Syncing…" + Overall(states)
            : states.Any(s => s.State == MirrorState.Held) ? "Deletions waiting for you"
            : folders.Any(p => p.Enabled && p.Job?.Mode == ScanMode.Manual) ? "Idle · manual backups use Sync now"
            : "Up to date";
        Mood = _settings.Paused ? TrayMood.Paused
            : waiting || states.Any(s => s.State == MirrorState.Error) ? TrayMood.Error
            : states.Any(s => s.State is MirrorState.Syncing or MirrorState.Starting) ? TrayMood.Syncing
            : states.Any(s => s.State == MirrorState.Held) ? TrayMood.Held
            : TrayMood.Idle;
        StatusText.Text = OverallStatus;

        // Google's word for a sign-in that expired or was revoked.
        if (states.Any(s => s.State == MirrorState.Error && s.Text.Contains("invalid_grant", StringComparison.Ordinal)))
            ShowNotice("Your Google sign-in expired or was revoked. Sign in again to keep syncing.", "Sign in", SignIn, "account");
        OverallChanged?.Invoke();
    }

    private void RefreshAccount()
    {
        // The status on the right already says when nobody is signed in.
        AccountText.Text = !_sync.SignedIn ? "" : _sync.AccountEmail ?? "Signed in";
        var folders = (_settings.Folders ?? []).Where(p => p.Enabled).ToList();
        if (!_sync.Account.HasClient && !_sync.KoofrSignedIn)
            ShowNotice("To get started, set up Google Drive or Koofr in Settings.", "Settings", () => OpenSettings(SettingsDialog.Tab.Google), "account");
        // Google is only worth nagging about if something uses it, or nothing else is set up.
        else if (_sync.Account.HasClient && !_sync.SignedIn && (!_sync.KoofrSignedIn || folders.Any(p => p.To == Destination.GoogleDrive)))
            ShowNotice("Sign in to Google Drive to start syncing.", "Sign in with Google", SignIn, "account");
        else if (!_sync.KoofrSignedIn && folders.Any(p => p.To == Destination.Koofr))
            ShowNotice("Sign in to Koofr to start syncing.", "Settings", () => OpenSettings(SettingsDialog.Tab.Koofr), "account");
        else if (folders.Any(p => p.To == Destination.GoogleDrive) && !_sync.Account.HasClient)
            ShowNotice("Load your Google OAuth client file and sign in, in Settings.", "Settings", () => OpenSettings(SettingsDialog.Tab.Google), "account");
        else if (_noticeKind == "account")
            Notice.IsVisible = false;
        RefreshStatus();
    }

    private async Task SignIn()
    {
        ShowNotice("Finish signing in in your browser…");
        await _sync.SignInAsync(_settings);
    }

    private static string LeftOut(FolderPair pair) =>
        pair.Skipped is { Length: > 0 } skipped ? $" · {skipped.Length} {(skipped.Length == 1 ? "subfolder" : "subfolders")} left out" : "";

    private static string[]? Stored(string[] skipped) => skipped.Length == 0 ? null : skipped;

    private static Border TreeBox(FolderTree tree)
    {
        var border = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = tree };
        border.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AppLineBrush"));
        return border;
    }

    private static string DrivePath(FolderPair pair) => pair.DriveName.Length == 0 ? TopOf(pair.To) : Place(pair.To) + " › " + pair.DriveName.Replace("/", " › ");

    internal static string Place(Destination to) => to == Destination.Koofr ? "Koofr" : "Google Drive";
    private static string TopOf(Destination to) => to == Destination.Koofr ? "the top of Koofr" : "My Drive";
    private bool SignedIn(Destination to) => to == Destination.Koofr ? _sync.KoofrSignedIn : _sync.SignedIn;

    // " 35%, about 4 min left" across every folder that's sending something. Folders run side by
    // side, so the slowest one decides when it's all done.
    private static string Overall(List<MirrorStatus> states)
    {
        var busy = states.Where(s => s.State == MirrorState.Syncing).Select(s => s.Progress).OfType<MirrorProgress>().ToList();
        if (busy.Count == 0) return "";
        var total = busy.Sum(p => p.Total);
        var percent = total == 0 ? 0 : (int)(100 * busy.Sum(p => p.Done) / total);
        return $" {percent}%" + TimeLeft(busy.Select(p => p.Remaining(DateTime.UtcNow)).Max(), ", ");
    }

    private static string TimeLeft(TimeSpan? left, string separator) => left switch
    {
        null => "",
        { TotalMinutes: < 1 } => separator + "less than a minute left",
        { TotalMinutes: < 90 } t => $"{separator}about {Math.Ceiling(t.TotalMinutes):0} min left",
        var t => $"{separator}about {t.Value.TotalHours:0.#} hours left"
    };

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB"
    };

    private async void Settings_Click(object? sender, RoutedEventArgs e) => await Run(() => OpenSettings(SettingsDialog.Tab.General));

    // From the tray menu. If a dialog is already open, that one comes to the front instead.
    internal Task OpenSettingsAsync()
    {
        if (OwnedWindows.FirstOrDefault() is { } open)
        {
            (Application.Current as App)?.ShowWindow();
            open.Activate();
            return Task.CompletedTask;
        }
        return Run(() => OpenSettings(SettingsDialog.Tab.General));
    }

    private async Task OpenSettings(SettingsDialog.Tab tab)
    {
        var koofr = _sync.KoofrSignedIn;
        var dialog = new SettingsDialog(_settings.Sync ?? new(), StartWithWindows.IsOn, _settings.AutoUpdateApp, _settings.AppCheckHours, _sync, SignIn, tab);
        var result = await ShowOwnedDialogAsync<SettingsDialog.Result?>(dialog);
        // Koofr sign-in takes effect in the dialog, so its folders start or stop now, even on Cancel.
        var restart = _sync.KoofrSignedIn != koofr;
        if (result != null)
        {
            if (result.StartWithWindows != StartWithWindows.IsOn) StartWithWindows.Set(result.StartWithWindows);
            if (result.AutoUpdateApp != _settings.AutoUpdateApp || result.AppCheckHours != _settings.AppCheckHours)
                Save(_settings with { AutoUpdateApp = result.AutoUpdateApp, AppCheckHours = result.AppCheckHours });
            if (result.Sync != (_settings.Sync ?? new()))
            {
                Save(_settings with { Sync = result.Sync });
                restart = true;
            }
        }
        if (!restart) return;
        await RestartSync();
        RefreshStatus();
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
        foreach (var theme in _themes.Themes.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase))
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
        var edit = new MenuItem { Header = "Edit themes…" };
        edit.Click += async (_, _) => await Run(async () =>
        {
            var dialog = new ThemeEditorDialog(_themes, _themes.Resolve(_settings).Name);
            dialog.Opened += (_, _) => AppThemes.ApplyTitleBar(dialog, _themes.Resolve(_settings));
            if (await dialog.ShowDialog<bool>(this)) ApplyTheme();
        });
        menu.Items.Add(edit);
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
            _themes.Reload(_settings.ColorTheme);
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
