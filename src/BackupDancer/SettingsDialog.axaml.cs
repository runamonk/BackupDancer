using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using BackupDancer.Core;

namespace BackupDancer;

public partial class SettingsDialog : Window
{
    internal enum Tab { General, Google, Koofr, Sync, Exclusions }
    internal sealed record Result(SyncSettings Sync, bool StartWithWindows, bool AutoUpdateApp, int AppCheckHours);

    private readonly SyncService _sync = null!;
    private readonly Func<Task> _signIn = null!;
    private readonly SyncSettings _original = new();
    private bool _signingIn;

    // Avalonia's runtime XAML loader needs a public parameterless constructor.
    public SettingsDialog()
    {
        InitializeComponent();
    }

    // Account changes happen straight away; Save only covers the rest.
    internal SettingsDialog(SyncSettings sync, bool startWithWindows, bool autoUpdateApp, int appCheckHours, SyncService service, Func<Task> signIn, Tab tab) : this()
    {
        AutoUpdateAppBox.IsChecked = autoUpdateApp;
        AutoUpdateAppHint.Text = $"Installs new releases from GitHub by itself, never in the middle of an upload. You have version {MainWindow.AppVersion}.";
        AppCheckHours.Value = appCheckHours;
        AppCheckRow.IsEnabled = autoUpdateApp;
        AutoUpdateAppBox.IsCheckedChanged += (_, _) => AppCheckRow.IsEnabled = AutoUpdateAppBox.IsChecked == true;
        _sync = service;
        _signIn = signIn;
        _original = sync;
        StartWithWindowsBox.IsChecked = startWithWindows;
        DeleteLimit.Value = sync.DeleteLimit;
        AskBeforeDeletesBox.IsChecked = sync.AskBeforeDeletes;
        DeleteLimit.IsEnabled = sync.AskBeforeDeletes;
        AskBeforeDeletesBox.IsCheckedChanged += (_, _) => DeleteLimit.IsEnabled = AskBeforeDeletesBox.IsChecked == true;
        WatchBox.IsChecked = sync.Watch;
        // Shown in the unit it was entered in, as long as it still divides evenly.
        var unit = sync.FullScanMinutes % Minutes(sync.FullScanUnit) == 0 ? sync.FullScanUnit : CheckUnit.Minutes;
        FullScanEvery.Value = sync.FullScanMinutes / Minutes(unit);
        FullScanUnit.SelectedIndex = (int)unit;
        // Days in the order this computer's calendar uses, after "every day".
        var first = (int)System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        _days = [null, .. Enumerable.Range(0, 7).Select(i => (DayOfWeek?)(DayOfWeek)((first + i) % 7))];
        FullScanDay.ItemsSource = _days.Select(d => d is { } day ? "on " + System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(day) : "every day").ToList();
        FullScanDay.SelectedIndex = Array.IndexOf(_days, sync.FullScanDay);
        FullScanAt.SelectedTime = TimeSpan.FromMinutes(sync.FullScanAt);
        EveryRadio.IsChecked = !sync.Scheduled;
        ScheduledRadio.IsChecked = sync.Scheduled;
        EveryRadio.IsCheckedChanged += (_, _) => ShowSchedule();
        FullScanDay.SelectionChanged += (_, _) => ShowSchedule();
        FullScanAt.SelectedTimeChanged += (_, _) => ShowSchedule();
        ShowSchedule();
        ExcludesBox.Text = string.Join(Environment.NewLine, sync.Excludes ?? Excludes.Defaults);
        DeveloperBox.Text = string.Join(Environment.NewLine, sync.DeveloperExcludes ?? Excludes.DeveloperDefaults);
        StandardForNewBox.IsChecked = sync.StandardForNew;
        DeveloperForNewBox.IsChecked = sync.DeveloperForNew;
        Tabs.SelectedIndex = (int)tab;
        AdvancedGoogle.IsExpanded = !_sync.Account.HasClient;
        RefreshAccount();
        RefreshKoofr();
        KoofrPassword.KeyDown += (_, e) => { if (e.Key == Key.Enter) KoofrSignIn_Click(null, new RoutedEventArgs()); };
        _sync.AccountChanged += RefreshAccount;
        Closed += (_, _) => _sync.AccountChanged -= RefreshAccount;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        }, RoutingStrategies.Tunnel);
    }

    private void RefreshAccount()
    {
        var account = _sync.Account;
        ClientText.Text = account.HasCustomClient
            ? account.ClientId is { } id ? "Custom client: " + id : "Couldn't read the custom client. Load it again."
            : account.HasBuiltInClient ? "Using Backup Dancer’s built-in client." : "This build requires a custom OAuth client file.";
        UseBuiltInButton.IsVisible = account.HasBuiltInClient && account.HasCustomClient;
        ClientActions.IsEnabled = !_sync.SignedIn && !_signingIn;
        AccountText.Text = _sync.SignedIn ? "Signed in" + (_sync.AccountEmail is { } email ? " as " + email : "") + "." : "Not signed in.";
        SignInButton.IsEnabled = account.HasClient && ClientActions.IsEnabled;
        SignOutButton.IsEnabled = _sync.SignedIn;
    }

    private void RefreshKoofr()
    {
        var email = _sync.Koofr.Load()?.Email;
        KoofrText.Text = email == null ? "Not signed in." : $"Signed in as {email}.";
        KoofrSignInPanel.IsVisible = KoofrSignInButton.IsVisible = email == null;
        KoofrSignOutButton.IsVisible = email != null;
    }

    private async void KoofrSignIn_Click(object? sender, RoutedEventArgs e)
    {
        var email = KoofrEmail.Text?.Trim() ?? "";
        var password = KoofrPassword.Text ?? "";
        if (email.Length == 0 || password.Length == 0) { ShowKoofrError("Enter your Koofr email and an app password."); return; }
        KoofrSignInButton.IsEnabled = false;
        KoofrText.Text = "Checking with Koofr…";
        try
        {
            await _sync.KoofrSignInAsync(new KoofrLogin(email, password));
            KoofrPassword.Text = "";
            ShowKoofrError(null);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or TaskCanceledException) { ShowKoofrError(error.Message); }
        KoofrSignInButton.IsEnabled = true;
        RefreshKoofr();
    }

    private void KoofrSignOut_Click(object? sender, RoutedEventArgs e)
    {
        try { _sync.KoofrSignOut(); ShowKoofrError(null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ShowKoofrError(error.Message); }
        RefreshKoofr();
    }

    private void ShowKoofrError(string? text)
    {
        KoofrError.Text = text;
        KoofrError.IsVisible = text != null;
    }

    private void ShowError(string? text)
    {
        GoogleError.Text = text;
        GoogleError.IsVisible = text != null;
    }

    private async void LoadClient_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose the OAuth client file from Google Cloud Console",
            FileTypeFilter = [new FilePickerFileType("Google client file") { Patterns = ["*.json"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        try
        {
            _sync.Account.SetClient(await File.ReadAllTextAsync(path));
            ShowError(null);
            _sync.NotifyAccountChanged();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ShowError(error.Message); }
    }

    private void UseBuiltIn_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            _sync.Account.UseBuiltInClient();
            ShowError(null);
            _sync.NotifyAccountChanged();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ShowError(error.Message); }
    }

    private async void SignIn_Click(object? sender, RoutedEventArgs e)
    {
        _signingIn = true;
        SignInButton.IsEnabled = ClientActions.IsEnabled = false;
        AccountText.Text = "Finish signing in in your browser…";
        try
        {
            await _signIn();
            ShowError(null);
        }
        catch (Exception error) { ShowError("Sign-in didn't finish: " + error.Message); }
        _signingIn = false;
        RefreshAccount();
    }

    private async void SignOut_Click(object? sender, RoutedEventArgs e)
    {
        try { await _sync.SignOutAsync(); ShowError(null); }
        catch (Exception error) { ShowError(error.Message); }
        RefreshAccount();
    }

    private void RestoreExcludes_Click(object? sender, RoutedEventArgs e) =>
        ExcludesBox.Text = string.Join(Environment.NewLine, Excludes.Defaults);

    private void RestoreDeveloper_Click(object? sender, RoutedEventArgs e) =>
        DeveloperBox.Text = string.Join(Environment.NewLine, Excludes.DeveloperDefaults);

    private static string[]? ReadRules(TextBox box, string[] defaults, string[]? original)
    {
        var rules = (box.Text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (rules.SequenceEqual(defaults)) return null;
        return original != null && rules.SequenceEqual(original) ? original : rules;
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        Close(new Result(Schedule(_original with
        {
            Excludes = ReadRules(ExcludesBox, Excludes.Defaults, _original.Excludes),
            DeveloperExcludes = ReadRules(DeveloperBox, Excludes.DeveloperDefaults, _original.DeveloperExcludes),
            StandardForNew = StandardForNewBox.IsChecked == true,
            DeveloperForNew = DeveloperForNewBox.IsChecked == true,
            DeleteLimit = (int)(DeleteLimit.Value ?? 100),
            AskBeforeDeletes = AskBeforeDeletesBox.IsChecked == true,
            FullScanMinutes = Math.Max(5, (int)(FullScanEvery.Value ?? 1) * Minutes((CheckUnit)FullScanUnit.SelectedIndex)),
            FullScanUnit = (CheckUnit)FullScanUnit.SelectedIndex,
            Watch = WatchBox.IsChecked == true
        }), StartWithWindowsBox.IsChecked == true, AutoUpdateAppBox.IsChecked == true, (int)(AppCheckHours.Value ?? 24)));
    }

    private DayOfWeek?[] _days = [];

    private SyncSettings Schedule(SyncSettings sync) => sync with
    {
        Scheduled = ScheduledRadio.IsChecked == true,
        FullScanDay = FullScanDay.SelectedIndex > 0 ? _days[FullScanDay.SelectedIndex] : null,
        FullScanAt = (int)(FullScanAt.SelectedTime ?? TimeSpan.FromHours(2)).TotalMinutes
    };

    // Only the chosen row can be changed, and the hint says when the next check is.
    private void ShowSchedule()
    {
        var scheduled = ScheduledRadio.IsChecked == true;
        FullScanEvery.IsEnabled = FullScanUnit.IsEnabled = !scheduled;
        FullScanDay.IsEnabled = FullScanAt.IsEnabled = scheduled;
        FullScanHint.Text = scheduled
            ? $"Next: {Schedule(_original).NextScheduled(DateTime.Now):dddd d MMMM} at {Schedule(_original).NextScheduled(DateTime.Now):t}. If the computer is off or asleep then, it runs as soon as it's back. Starting the app or saving changes doesn't run it early."
            : "Also runs every time the app starts. It catches anything the watcher missed, or everything if it's off. At least 5 minutes.";
    }

    private static int Minutes(CheckUnit unit) => unit switch { CheckUnit.Days => 24 * 60, CheckUnit.Hours => 60, _ => 1 };

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
