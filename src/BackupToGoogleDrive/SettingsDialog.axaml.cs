using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive;

public partial class SettingsDialog : Window
{
    internal enum Tab { General, OneDrive, Sync }
    internal sealed record Result(SyncSettings Sync, bool StartWithWindows, string ClientId);

    private readonly SyncService _sync = null!;
    private readonly Func<string, Task> _signIn = null!;
    private readonly Func<Task> _signOut = null!;
    private readonly SyncSettings _original = new();

    // Avalonia's runtime XAML loader needs a public parameterless constructor.
    public SettingsDialog()
    {
        InitializeComponent();
    }

    // Signing in and out happen straight away; Save covers the rest.
    internal SettingsDialog(SyncSettings sync, bool startWithWindows, string? clientId, SyncService service,
        Func<string, Task> signIn, Func<Task> signOut, Tab tab) : this()
    {
        _sync = service;
        _signIn = signIn;
        _signOut = signOut;
        _original = sync;
        StartWithWindowsBox.IsChecked = startWithWindows;
        ClientIdBox.Text = clientId;
        DeleteLimit.Value = sync.DeleteLimit;
        FullScanMinutes.Value = sync.FullScanMinutes;
        ExcludesBox.Text = string.Join(Environment.NewLine, sync.Excludes ?? Excludes.Defaults);
        Tabs.SelectedIndex = (int)tab;
        RefreshAccount();
        ClientIdBox.TextChanged += (_, _) => RefreshAccount();
        _sync.AccountChanged += RefreshAccount;
        Closed += (_, _) => _sync.AccountChanged -= RefreshAccount;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        }, RoutingStrategies.Tunnel);
    }

    private string ClientId => ClientIdBox.Text?.Trim() ?? "";

    private void RefreshAccount()
    {
        AccountText.Text = _sync.SignedIn ? $"Signed in as {_sync.AccountEmail}." : "Not signed in.";
        SignInButton.IsEnabled = ClientId.Length > 0 && !_sync.SignedIn;
        SignOutButton.IsEnabled = _sync.SignedIn;
        ClientIdBox.IsEnabled = !_sync.SignedIn;
    }

    private void ShowError(string? text)
    {
        AccountError.Text = text;
        AccountError.IsVisible = text != null;
    }

    private async void SignIn_Click(object? sender, RoutedEventArgs e)
    {
        SignInButton.IsEnabled = false;
        AccountText.Text = "Finish signing in in your browser…";
        try
        {
            await _signIn(ClientId);
            ShowError(null);
        }
        catch (Exception error) { ShowError("Sign-in didn't finish: " + error.Message); }
        RefreshAccount();
    }

    private async void SignOut_Click(object? sender, RoutedEventArgs e)
    {
        try { await _signOut(); ShowError(null); }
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
            FullScanMinutes = (int)(FullScanMinutes.Value ?? 60)
        }, StartWithWindowsBox.IsChecked == true, ClientId));
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
