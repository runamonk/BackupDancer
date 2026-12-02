using System.Diagnostics;
using Avalonia.Threading;
using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive;

internal sealed record LogLine(DateTime Time, string Folder, string Text)
{
    public override string ToString() => $"{Time:HH:mm:ss}  {Folder}  {Text}";
}

// Owns the account, the state database and one mirror per folder. Events arrive on the UI thread.
internal sealed class SyncService : IAsyncDisposable
{
    private const int KeptLines = 500;
    private readonly SyncState _state = new(Path.Combine(AppSettings.Folder, "state.db"));
    private readonly Dictionary<string, FolderMirror> _mirrors = [];
    private readonly Dictionary<string, string> _names = [];
    private readonly Lock _logLock = new();
    private readonly string _logFile = Path.Combine(AppSettings.Folder, "activity.log");

    public OneDriveAccount Account { get; } = new(Path.Combine(AppSettings.Folder, "auth"));
    public string? AccountEmail { get; private set; }
    public bool SignedIn => AccountEmail != null;
    public List<LogLine> Log { get; } = [];
    public IReadOnlyDictionary<string, FolderMirror> Mirrors => _mirrors;

    public event Action<string>? StatusChanged;
    public event Action<LogLine>? Logged;
    public event Action? AccountChanged;

    public async Task StartAsync(AppSettings settings)
    {
        await StopAsync();
        var clientId = settings.OneDriveClientId ?? "";
        try { AccountEmail = await Account.SignedInAsAsync(clientId); }
        catch (Exception e)
        {
            Write("", "Could not load the OneDrive sign-in: " + e.Message);
            AccountEmail = null;
        }
        AccountChanged?.Invoke();
        if (AccountEmail == null || settings.Paused) return;

        var drive = new OneDriveClient(Account.Tokens(clientId));
        var options = (settings.Sync ?? new()).Options;
        foreach (var pair in settings.Folders ?? [])
        {
            if (!pair.Enabled) continue;
            var mirror = new FolderMirror(pair.Id, pair.LocalPath, pair.DriveName, drive, _state, options);
            _names[pair.Id] = Path.GetFileName(Path.TrimEndingDirectorySeparator(pair.LocalPath));
            mirror.StatusChanged += m => Dispatcher.UIThread.Post(() => StatusChanged?.Invoke(m.PairId));
            mirror.Logged += (m, text) => Write(_names[m.PairId], text);
            _mirrors[pair.Id] = mirror;
            mirror.Start();
        }
    }

    public async Task StopAsync()
    {
        var stopping = _mirrors.Values.ToList();
        _mirrors.Clear();
        foreach (var mirror in stopping) await mirror.StopAsync();
        foreach (var mirror in stopping) mirror.Dispose();
    }

    public async Task SignInAsync(AppSettings settings)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var email = await Account.SignInAsync(settings.OneDriveClientId ?? "", timeout.Token);
        Write("", "Signed in to OneDrive as " + email);
        await StartAsync(settings);
    }

    public async Task SignOutAsync(AppSettings settings)
    {
        await StopAsync();
        await Account.SignOutAsync(settings.OneDriveClientId ?? "");
        AccountEmail = null;
        Write("", "Signed out of OneDrive");
        AccountChanged?.Invoke();
    }

    // OneDrive keeps the files; this computer just stops tracking them.
    public void Forget(string pairId) => _state.Forget(pairId);

    private void Write(string folder, string text)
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
        await StopAsync();
        _state.Dispose();
    }
}
