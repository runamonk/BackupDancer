using System.Diagnostics;
using Avalonia.Threading;
using BackupDancer.Core;

namespace BackupDancer;

internal sealed record LogLine(DateTime Time, string Folder, string Text)
{
    public override string ToString() => $"{Time:HH:mm:ss}  {Folder}  {Text}";
}

// Owns the accounts, the state database and one mirror per folder. Events arrive on the UI thread.
internal sealed class SyncService : IAsyncDisposable
{
    private const int KeptLines = 500;
    private readonly SyncState _state = new(Path.Combine(AppSettings.Folder, "state.db"));
    private readonly Dictionary<string, FolderMirror> _mirrors = [];
    private readonly Dictionary<string, string> _names = [];
    private readonly Lock _logLock = new();
    private readonly string _logFile = Path.Combine(AppSettings.Folder, "activity.log");
    private GoogleDriveClient? _drive;
    private KoofrClient? _koofr;
    private bool? _koofrSignedIn;
    // Folders having duplicates removed, and what their row says meanwhile. UI thread only.
    private readonly Dictionary<string, (string Text, CancellationTokenSource Stop)> _cleanups = [];

    public GoogleAccount Account { get; } = new(Path.Combine(AppSettings.Folder, "auth"));
    public KoofrAccount Koofr { get; } = new(Path.Combine(AppSettings.Folder, "auth"));
    public string? AccountEmail { get; private set; }
    public bool SignedIn { get; private set; }
    public bool KoofrSignedIn => _koofrSignedIn ??= Koofr.Load() != null;
    public List<LogLine> Log { get; } = [];
    public IReadOnlyDictionary<string, FolderMirror> Mirrors => _mirrors;

    public event Action<string>? StatusChanged;
    public event Action<LogLine>? Logged;
    public event Action? AccountChanged;

    public async Task StartAsync(AppSettings settings)
    {
        await StopAsync();
        Google.Apis.Auth.OAuth2.UserCredential? credential;
        try { credential = await Account.LoadAsync(CancellationToken.None); }
        catch (Exception e)
        {
            Write("", "Could not load the Google sign-in: " + e.Message);
            credential = null;
        }
        SignedIn = credential != null;
        AccountChanged?.Invoke();
        _drive = credential == null ? null : GoogleDriveClient.Create(credential);
        _koofr = KoofrSignedIn ? new KoofrClient(Koofr) : null;
        if (settings.Paused) return;
        if (_drive != null) _ = RefreshEmailAsync(_drive);
        foreach (var pair in settings.Folders ?? [])
        {
            // Folders for a service nobody is signed in to wait until someone is.
            if (!pair.Enabled || _cleanups.ContainsKey(pair.Id) || Client(pair) is not { } drive) continue;
            var options = (pair.Job ?? new()).Resolve(settings.Sync ?? new());
            var mirror = new FolderMirror(pair.Id, pair.LocalPath, pair.DriveName, drive, _state, options with { SkippedFolders = pair.Skipped ?? [] });
            _names[pair.Id] = Path.GetFileName(Path.TrimEndingDirectorySeparator(pair.LocalPath));
            mirror.StatusChanged += m => Dispatcher.UIThread.Post(() => StatusChanged?.Invoke(m.PairId));
            mirror.Logged += (m, text) => Write(_names[m.PairId], text);
            _mirrors[pair.Id] = mirror;
            mirror.Start();
        }
    }

    private IDriveClient? Client(FolderPair pair) => pair.To == Destination.Koofr ? _koofr : _drive;

    private async Task RefreshEmailAsync(GoogleDriveClient drive)
    {
        try { AccountEmail = await drive.AccountEmailAsync(CancellationToken.None); }
        catch (Exception e) { Trace.TraceWarning("Could not read the account email: " + e.Message); }
        Dispatcher.UIThread.Post(() => AccountChanged?.Invoke());
    }

    public async Task StopAsync()
    {
        var stopping = _mirrors.Values.ToList();
        _mirrors.Clear();
        foreach (var mirror in stopping) await mirror.StopAsync();
        foreach (var mirror in stopping) mirror.Dispose();
    }

    public string? Cleanup(string pairId) => _cleanups.TryGetValue(pairId, out var cleanup) ? cleanup.Text : null;
    public bool Cleaning => _cleanups.Count > 0;

    public void StopCleanups()
    {
        foreach (var cleanup in _cleanups.Values) cleanup.Stop.Cancel();
    }

    // Stops this folder syncing while it runs; the caller starts it again.
    public async Task RemoveDuplicatesAsync(FolderPair pair)
    {
        var drive = Client(pair) ?? throw new IOException($"Sign in to {MainWindow.Place(pair.To)} first.");
        if (_cleanups.ContainsKey(pair.Id)) return;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(pair.LocalPath));
        using var stop = new CancellationTokenSource();
        void Show(string text)
        {
            _cleanups[pair.Id] = (text, stop);
            StatusChanged?.Invoke(pair.Id);
        }
        Show("Removing duplicates…");
        try
        {
            if (_mirrors.Remove(pair.Id, out var mirror))
            {
                await mirror.StopAsync();
                mirror.Dispose();
            }
            Write(name, "Looking for duplicates in " + drive.Name);
            var (files, folders) = await Task.Run(() => FolderMirror.RemoveDuplicatesAsync(pair.DriveName, drive, _state,
                text => Write(name, text),
                count => Dispatcher.UIThread.Post(() => { if (_cleanups.ContainsKey(pair.Id)) Show($"Removing duplicates… {count:N0} folders checked"); }),
                stop.Token));
            Write(name, $"Duplicate cleanup done: {files:N0} files removed, {folders:N0} folders merged");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { Write(name, "Duplicate cleanup stopped"); }
        catch (Exception e)
        {
            Write(name, "Duplicate cleanup failed: " + e.Message);
            throw;
        }
        finally
        {
            _cleanups.Remove(pair.Id);
            StatusChanged?.Invoke(pair.Id);
        }
    }

    public async Task SignInAsync(AppSettings settings)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await Account.SignInAsync(timeout.Token);
        Write("", "Signed in to Google Drive");
        await StartAsync(settings);
    }

    public async Task SignOutAsync()
    {
        StopCleanups();
        await StopAsync();
        await Account.SignOutAsync(CancellationToken.None);
        _drive = null;
        AccountEmail = null;
        SignedIn = false;
        Write("", "Signed out of Google Drive");
        AccountChanged?.Invoke();
    }

    // Saved only once Koofr has accepted it.
    public async Task KoofrSignInAsync(KoofrLogin login)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await KoofrClient.SignInAsync(login, timeout.Token);
        Koofr.Save(login);
        _koofrSignedIn = true;
        Write("", "Signed in to Koofr as " + login.Email);
    }

    public void KoofrSignOut()
    {
        Koofr.Clear();
        _koofrSignedIn = false;
        Write("", "Signed out of Koofr");
    }

    // For changes made straight on Account, such as loading a client file.
    public void NotifyAccountChanged() => AccountChanged?.Invoke();

    // The service keeps the files; this computer just stops tracking them.
    public void Forget(string pairId) => _state.Forget(pairId);

    // Moves what's already uploaded to the new place. Stops syncing first; the caller starts it again.
    public async Task MoveDestinationAsync(FolderPair pair, string to)
    {
        var drive = Client(pair) ?? throw new IOException($"Sign in to {MainWindow.Place(pair.To)} first, so the folder can be moved there.");
        await StopAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        await FolderMirror.MoveDestinationAsync(pair.Id, to, drive, _state, timeout.Token);
        Write(_names.GetValueOrDefault(pair.Id, ""), $"Moved to {(to.Length == 0 ? "the top" : to)} in {drive.Name}");
    }

    internal void Write(string folder, string text)
    {
        var line = new LogLine(DateTime.Now, folder, text);
        lock (_logLock)
        {
            try
            {
                // Rolls over at 5 MB, keeping one older file.
                if (File.Exists(_logFile) && new FileInfo(_logFile).Length > 5 * 1024 * 1024)
                    File.Move(_logFile, Path.ChangeExtension(_logFile, ".old.log"), true);
                File.AppendAllText(_logFile, $"{line.Time:yyyy-MM-dd} {line}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.TraceWarning("Could not write the log: " + e.Message); }
        }
        Dispatcher.UIThread.Post(() =>
        {
            Log.Add(line);
            if (Log.Count > KeptLines) Log.RemoveRange(0, Log.Count - KeptLines);
            Logged?.Invoke(line);
        });
    }

    public async ValueTask DisposeAsync()
    {
        StopCleanups();
        await StopAsync();
        _state.Dispose();
    }
}
