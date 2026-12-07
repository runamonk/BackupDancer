using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive;

public partial class SettingsDialog : Window
{
    internal enum Tab { General, Google, Koofr, Sync }
    internal sealed record Result(SyncSettings Sync, bool StartWithWindows, bool AutoUpdateApp, int AppCheckHours);

    private readonly SyncService _sync = null!;
    private readonly Func<Task> _signIn = null!;
    private readonly SyncSettings _original = new();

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
        WatchBox.IsChecked = sync.Watch;
        // Shown in the unit it was entered in, as long as it still divides evenly.
        var unit = sync.FullScanMinutes % Minutes(sync.FullScanUnit) == 0 ? sync.FullScanUnit : CheckUnit.Minutes;
        FullScanEvery.Value = sync.FullScanMinutes / Minutes(unit);
        FullScanUnit.SelectedIndex = (int)unit;
        ExcludesBox.Text = string.Join(Environment.NewLine, sync.Excludes ?? Excludes.Defaults);
        Tabs.SelectedIndex = (int)tab;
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
        ClientText.Text = _sync.Account.ClientId is { } id ? "Loaded: " + id : "No client file loaded yet.";
        AccountText.Text = _sync.SignedIn ? "Signed in" + (_sync.AccountEmail is { } email ? " as " + email : "") + "." : "Not signed in.";
        SignInButton.IsEnabled = _sync.Account.HasClient && !_sync.SignedIn;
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

    private async void SignIn_Click(object? sender, RoutedEventArgs e)
    {
        SignInButton.IsEnabled = false;
        AccountText.Text = "Finish signing in in your browser…";
        try
        {
            await _signIn();
            ShowError(null);
        }
        catch (Exception error) { ShowError("Sign-in didn't finish: " + error.Message); }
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

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        var excludes = (ExcludesBox.Text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        Close(new Result(_original with
        {
            // Saved as null while they match the defaults, so later default changes still apply.
            Excludes = excludes.SequenceEqual(Excludes.Defaults) ? null : excludes,
            DeleteLimit = (int)(DeleteLimit.Value ?? 100),
            FullScanMinutes = Math.Max(5, (int)(FullScanEvery.Value ?? 1) * Minutes((CheckUnit)FullScanUnit.SelectedIndex)),
            FullScanUnit = (CheckUnit)FullScanUnit.SelectedIndex,
            Watch = WatchBox.IsChecked == true
        }, StartWithWindowsBox.IsChecked == true, AutoUpdateAppBox.IsChecked == true, (int)(AppCheckHours.Value ?? 24)));
    }

    private static int Minutes(CheckUnit unit) => unit switch { CheckUnit.Days => 24 * 60, CheckUnit.Hours => 60, _ => 1 };

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
