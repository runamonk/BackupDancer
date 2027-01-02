using System.Security.Cryptography;

namespace BackupDancer.Core;

public enum MirrorState { Starting, Idle, Syncing, Held, Error, Stopped }

// Progress is set while files are going up; RetryAtUtc after an error.
public sealed record MirrorStatus(MirrorState State, string Text, int HeldDeletes = 0, DateTime? LastSyncUtc = null,
    MirrorProgress? Progress = null, DateTime? RetryAtUtc = null);

// What one pass has to do: folders to make, then files to send. Bytes include how far into the
// current file it is.
public sealed record MirrorProgress(int FilesDone, int FilesTotal, long BytesDone, long BytesTotal, DateTime StartedUtc,
    int FoldersDone = 0, int FoldersTotal = 0)
{
    // Every file or folder costs a couple of round trips on top of its bytes; call it a megabyte's
    // worth. Without this, a pile of small files would say "a few seconds left" for an hour.
    private const long ItemCost = 1 << 20;

    public bool MakingFolders => FoldersDone < FoldersTotal;
    public double Fraction => Total == 0 ? 0 : Math.Clamp((double)Done / Total, 0, 1);
    public long BytesUploaded { get; init; }
    public DateTime? UploadStartedUtc { get; init; }
    // Work, for adding folders together: bytes plus that megabyte per item.
    public long Done => BytesDone + (FilesDone + FoldersDone) * ItemCost;
    public long Total => BytesTotal + (FilesTotal + FoldersTotal) * ItemCost;

    // Null until there's enough to go on.
    public TimeSpan? Remaining(DateTime nowUtc)
    {
        var elapsed = nowUtc - StartedUtc;
        if (elapsed < TimeSpan.FromSeconds(3) || Done <= 0) return null;
        return elapsed * ((double)(Total - Done) / Done);
    }

    public long? UploadBytesPerSecond(DateTime nowUtc)
    {
        if (BytesUploaded <= 0 || UploadStartedUtc is not { } started) return null;
        var seconds = (nowUtc - started).TotalSeconds;
        return seconds >= 3 ? (long)Math.Round(BytesUploaded / seconds) : null;
    }
}

public sealed record MirrorOptions
{
    public IReadOnlyList<string> ExcludePatterns { get; init; } = Excludes.Defaults;
    // More file deletions than this in one go wait for the user. 0 asks about every delete.
    public int DeleteLimit { get; init; } = 100;
    // How long the folder must be quiet before a batch of changes is sent.
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(3);
    // The watcher can miss things, so the whole folder is compared this often anyway.
    public TimeSpan FullScanEvery { get; init; } = TimeSpan.FromHours(1);
    // Off: no watcher, so changes are only found by full checks (and SyncNow).
    public bool Watch { get; init; } = true;
    public bool ManualOnly { get; init; }
    // Set for a full check at a time of day (such as Saturdays at 2am) instead of every FullScanEvery.
    // Given the time now (UTC), says when the next one is due (UTC).
    public Func<DateTime, DateTime>? NextFullScan { get; init; }

    // The next time a day and time comes round, in local time. A null day is every day.
    public static DateTime NextAt(DateTime nowLocal, DayOfWeek? day, TimeSpan time)
    {
        var next = nowLocal.Date + time;
        while (next <= nowLocal || day is { } d && next.DayOfWeek != d) next = next.AddDays(1);
        return next;
    }
    // Subfolders unchecked in the tree, relative to the folder. Left out like excludes, so anything
    // already uploaded from them is deleted from the service.
    public IReadOnlyCollection<string> SkippedFolders { get; init; } = [];
}

// One-way mirror of a local folder into a Google Drive or Koofr folder. The watcher only says where to
// look; every change is decided by comparing the disk with what SyncState says is already uploaded.
public sealed class FolderMirror : IDisposable
{
    private sealed record LocalItem(string Path, bool IsDirectory, long Size, long ModifiedTicks);

    private readonly string _pair;
    private readonly string _root;
    private readonly string _driveName;
    private readonly IDriveClient _drive;
    private readonly SyncState _state;
    private readonly MirrorOptions _options;
    private readonly Excludes _excludes;

    private readonly Lock _lock = new();
    private readonly HashSet<string> _dirty = new(PathRules.Comparer);
    private readonly List<(string From, string To)> _renames = [];
    private bool _full;
    private bool _deletesApproved;
    private DateTime _lastEventUtc;
    private readonly SemaphoreSlim _wake = new(0);

    private FileSystemWatcher? _watcher;
    private volatile bool _watcherBroken;
    private CancellationTokenSource? _stop;
    private Task? _worker;
    private string _rootId = "";
    private int _held;
    private DateTime? _lastSyncUtc;
    private MirrorProgress? _progress;
    private DateTime? _retryAtUtc;

    public FolderMirror(string pairId, string root, string driveName, IDriveClient drive, SyncState state, MirrorOptions options)
    {
        _pair = pairId;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _driveName = driveName;
        _drive = drive;
        _state = state;
        _options = options;
        _excludes = new Excludes(options.ExcludePatterns);
        Status = new MirrorStatus(MirrorState.Stopped, "Stopped");
    }

    public string PairId => _pair;
    public MirrorStatus Status { get; private set; }
    public event Action<FolderMirror>? StatusChanged;
    public event Action<FolderMirror, string>? Logged;

    public void Start()
    {
        if (_worker != null) return;
        _stop = new CancellationTokenSource();
        DateTime? wait = null;
        // Scheduled folders wait their turn, unless a full check was missed, cut short or failed.
        if (!_options.ManualOnly && _options.NextFullScan is { } schedule && !(_state.Due(_pair) <= DateTime.UtcNow))
        {
            wait = schedule(DateTime.UtcNow);
            _state.SetDue(_pair, wait.Value);
        }
        if (_options.ManualOnly) SetStatus(MirrorState.Idle, "Manual only · waiting for Sync now");
        else if (wait is { } next) SetStatus(MirrorState.Idle, $"Next sync {next.ToLocalTime():ddd} {next.ToLocalTime():t}");
        else
        {
            SetStatus(MirrorState.Starting, "Starting…");
            SyncNow();
        }
        _worker = Task.Run(() => RunAsync(wait, _stop.Token));
    }

    public async Task StopAsync()
    {
        if (_worker == null) return;
        _stop!.Cancel();
        StopWatcher();
        try { await _worker; } catch (OperationCanceledException) { }
        _worker = null;
        _stop.Dispose();
        SetStatus(MirrorState.Stopped, "Stopped");
    }

    public void SyncNow()
    {
        lock (_lock) _full = true;
        _wake.Release();
    }

    // Lets held deletes go through on the next pass.
    public void ApproveDeletes()
    {
        lock (_lock) { _deletesApproved = true; _full = true; }
        _wake.Release();
    }

    private async Task RunAsync(DateTime? firstFull, CancellationToken cancel)
    {
        var nextFull = _options.ManualOnly ? DateTime.MaxValue : firstFull ?? DateTime.UtcNow;
        // Nothing runs until then, but changes made meanwhile are still watched for.
        if (firstFull != null)
        {
            try { StartWatcher(); }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { Log("Error: " + e.Message); }
        }
        while (!cancel.IsCancellationRequested)
        {
            // A minute at most, then look at the clock again: a long wait can sleep through a
            // scheduled check when the computer does, or when the clock changes.
            var wait = nextFull - DateTime.UtcNow;
            if (wait > TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
            try
            {
                if (_options.ManualOnly) await _wake.WaitAsync(cancel);
                else await _wake.WaitAsync(wait < TimeSpan.Zero ? TimeSpan.Zero : wait, cancel);
                // Let a burst of changes finish before sending any of it.
                while (true)
                {
                    DateTime last;
                    lock (_lock) last = _lastEventUtc;
                    var quiet = DateTime.UtcNow - last;
                    if (quiet >= _options.Settle) break;
                    await Task.Delay(_options.Settle - quiet, cancel);
                }
            }
            catch (OperationCanceledException) { return; }
            while (_wake.CurrentCount > 0) _wake.Wait(0);

            bool full, approved;
            string[] dirty;
            (string From, string To)[] renames;
            lock (_lock)
            {
                full = _full || DateTime.UtcNow >= nextFull;
                approved = _deletesApproved;
                dirty = [.. _dirty];
                renames = [.. _renames];
                _full = _deletesApproved = false;
                _dirty.Clear();
                _renames.Clear();
            }
            if (full && !_options.ManualOnly) nextFull = _options.NextFullScan?.Invoke(DateTime.UtcNow) ?? DateTime.UtcNow + _options.FullScanEvery;
            if (!full && dirty.Length == 0 && renames.Length == 0) continue;

            var scheduled = full && _options.NextFullScan != null && !_options.ManualOnly;
            _retryAtUtc = null;
            SetStatus(MirrorState.Syncing, "Syncing…");
            try
            {
                if (!_options.ManualOnly) StartWatcher();
                // Owed until it finishes, so a restart part way through carries on.
                if (scheduled) _state.SetDue(_pair, DateTime.UtcNow);
                var busy = await SyncAsync(renames, full ? null : dirty, approved, cancel);
                if (busy.Count > 0 && !_options.ManualOnly) _ = RetryLater(busy, cancel);
                if (scheduled && _held == 0) _state.SetDue(_pair, nextFull);
                _lastSyncUtc = DateTime.UtcNow;
                _progress = null;
                if (_held > 0) SetStatus(MirrorState.Held, $"{_held} {(_held == 1 ? "deletion is" : "deletions are")} waiting for you");
                else if (busy.Count > 0 && _options.ManualOnly) SetStatus(MirrorState.Error, "Files were busy. Run Sync now to retry.");
                else SetStatus(MirrorState.Idle, _options.ManualOnly ? "Manual only" : "Up to date");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                // Nothing is lost: the next full pass finds whatever this one didn't send.
                Log("Error: " + e.Message);
                _progress = null;
                if (_options.ManualOnly)
                {
                    SetStatus(MirrorState.Error, e.Message);
                    continue;
                }
                lock (_lock) _full = true;
                nextFull = DateTime.UtcNow + TimeSpan.FromMinutes(1);
                _retryAtUtc = nextFull;
                SetStatus(MirrorState.Error, e.Message);
            }
        }
    }

    // Files that were still being written or were locked get another go shortly.
    private async Task RetryLater(List<string> paths, CancellationToken cancel)
    {
        try { await Task.Delay(_options.Settle * 2, cancel); }
        catch (OperationCanceledException) { return; }
        lock (_lock) foreach (var path in paths) _dirty.Add(path);
        _wake.Release();
    }

    // Null paths compares the whole folder. Returns files that were busy and should be tried again.
    internal async Task<List<string>> SyncAsync(IReadOnlyCollection<(string From, string To)> renames, IReadOnlyCollection<string>? paths,
        bool deletesApproved, CancellationToken cancel)
    {
        if (!Directory.Exists(_root)) throw new IOException($"{_root} is missing, so nothing was changed in {_drive.Name}.");
        await RootIdAsync(paths == null, cancel);
        var scopes = new List<string>(paths ?? []);
        foreach (var (from, to) in renames)
        {
            if (!await TryRenameAsync(from, to, cancel)) scopes.Add(from);
            scopes.Add(to);
        }
        return await ReconcileAsync(paths == null ? null : scopes, deletesApproved, cancel);
    }

    private async Task RootIdAsync(bool check, CancellationToken cancel)
    {
        var id = _state.RootId(_pair);
        // The top of My Drive can't be checked (Drive says it doesn't exist) and can't be deleted.
        if (id != null && id != IDriveClient.Top && check && !await _drive.ExistsAsync(id, cancel))
        {
            Log($"{_driveName} was deleted in {_drive.Name}. Uploading everything again.");
            _state.Forget(_pair);
            id = null;
        }
        if (id == null)
        {
            id = await DestinationIdAsync(_drive, _driveName, cancel);
            _state.SetRoot(_pair, id);
            Log(id == IDriveClient.Top ? $"Using the top of {_drive.Name}" : $"Using {_driveName} in {_drive.Name}");
        }
        _rootId = id;
    }

    // A path such as Backups/Laptop/my.files; empty is the top of the service. Folders that already
    // exist on the way are used as they are.
    private static async Task<string> DestinationIdAsync(IDriveClient drive, string path, CancellationToken cancel)
    {
        var id = IDriveClient.Top;
        foreach (var name in Segments(path)) id = await drive.CreateFolderAsync(name, id, cancel);
        return id;
    }

    private static string[] Segments(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Points a folder somewhere else in the service by moving what's already there, not uploading it again.
    // Call it with the mirror stopped. Nothing to do if the folder hasn't been uploaded yet.
    public static async Task MoveDestinationAsync(string pairId, string to, IDriveClient drive, SyncState state, CancellationToken cancel)
    {
        var rootId = state.RootId(pairId);
        if (rootId == null) return;
        var parts = Segments(to);
        if (rootId != IDriveClient.Top && parts.Length > 0)
        {
            // Folder to folder: one move, and everything inside comes along.
            var parent = await DestinationIdAsync(drive, string.Join('/', parts[..^1]), cancel);
            var moved = await drive.MoveAsync(rootId, parts[^1], parent, cancel);
            if (moved == rootId) return;
            state.ReplaceIds(pairId, rootId, moved);
            state.SetRoot(pairId, moved);
            return;
        }
        // To or from the top of the service there's no folder to move, so what's in it moves piece by piece.
        // If this stops halfway, doing it again finishes the job.
        var target = await DestinationIdAsync(drive, to, cancel);
        if (target == rootId) return;
        foreach (var entry in state.Under(pairId, "").Where(e => !e.Path.Contains(Path.DirectorySeparatorChar)))
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var moved = await drive.MoveAsync(entry.DriveId, Path.GetFileName(entry.Path), target, cancel);
                if (moved != entry.DriveId) state.ReplaceIds(pairId, entry.DriveId, moved);
            }
            catch (DriveItemMissingException) { state.Remove(pairId, entry.Path); }
        }
        state.SetRoot(pairId, target);
    }

    // Trashes identical copies and merges same-named folders, in Google Drive (Koofr can't have either).
    // Copies whose contents differ are only reported. Call it with the mirror stopped.
    public static async Task<(int Files, int Folders)> RemoveDuplicatesAsync(string destination, IDriveClient drive, SyncState state,
        Action<string> log, Action<int> checkedFolders, CancellationToken cancel)
    {
        var tracked = state.TrackedIds();
        int files = 0, folders = 0, seen = 0;

        // Keeps the copy already tracked here, otherwise the oldest.
        DriveListing Keeper(IEnumerable<DriveListing> copies) => copies.FirstOrDefault(c => tracked.Contains(c.Id)) ?? copies.First();

        async Task<string> MergeAsync(List<DriveListing> copies, string path)
        {
            var keep = Keeper(copies);
            foreach (var extra in copies.Where(c => c.Id != keep.Id))
            {
                foreach (var child in await drive.ListAsync(extra.Id, cancel))
                    await drive.MoveAsync(child.Id, child.Name, keep.Id, cancel);
                await drive.TrashAsync(extra.Id, cancel);
                state.Repoint(extra.Id, keep.Id);
                folders++;
                log("Merged duplicate folder " + path);
            }
            return keep.Id;
        }

        async Task CleanAsync(string folderId, string path)
        {
            cancel.ThrowIfCancellationRequested();
            var listing = await drive.ListAsync(folderId, cancel);
            foreach (var named in listing.Where(l => !l.IsFolder && l.Md5 != null).GroupBy(l => l.Name, StringComparer.Ordinal))
            {
                var different = 0;
                foreach (var same in named.GroupBy(l => (l.Size, l.Md5)))
                {
                    different++;
                    var keep = Keeper(same);
                    foreach (var extra in same.Where(c => c.Id != keep.Id))
                    {
                        await drive.TrashAsync(extra.Id, cancel);
                        state.Repoint(extra.Id, keep.Id);
                        files++;
                        log("Removed duplicate " + path + named.Key);
                    }
                }
                if (different > 1) log($"Left {different} different versions of {path}{named.Key}");
            }
            checkedFolders(++seen);
            foreach (var named in listing.Where(l => l.IsFolder).GroupBy(l => l.Name, StringComparer.Ordinal))
                await CleanAsync(await MergeAsync([.. named], path + named.Key), path + named.Key + "/");
        }

        // The destination and the folders above it can be doubled too.
        var id = IDriveClient.Top;
        foreach (var name in Segments(destination))
        {
            var copies = (await drive.ListAsync(id, cancel)).Where(l => l.IsFolder && l.Name == name).ToList();
            if (copies.Count == 0) return (files, folders);
            id = await MergeAsync(copies, name);
        }
        await CleanAsync(id, "");
        return (files, folders);
    }

    // A rename the watcher saw: one call to the service, even for a whole folder.
    private async Task<bool> TryRenameAsync(string from, string to, CancellationToken cancel)
    {
        if (_excludes.IsExcluded(to) || IsSkipped(to)) return false;
        var entry = _state.Get(_pair, from);
        if (entry == null) return false;
        if (!PathRules.AreEqual(from, to) && _state.Get(_pair, to) != null) return false;
        var full = Path.Combine(_root, to);
        if (entry.IsDirectory ? !Directory.Exists(full) : !File.Exists(full)) return false;
        try { await MoveAsync(entry, to, cancel); }
        catch (DriveItemMissingException) { _state.Remove(_pair, from); return false; }
        Log($"Renamed {from} → {to}");
        return true;
    }

    private async Task<List<string>> ReconcileAsync(IReadOnlyCollection<string>? paths, bool deletesApproved, CancellationToken cancel)
    {
        var full = paths == null;
        var local = new Dictionary<string, LocalItem>(PathRules.Comparer);
        var known = new Dictionary<string, SyncEntry>(PathRules.Comparer);
        var unreadable = new List<string>();
        _progress = null;
        if (full) SetStatus(MirrorState.Syncing, "Checking for changes…");
        foreach (var scope in full ? [""] : Collapse(paths!))
        {
            Scan(scope, local, unreadable);
            foreach (var entry in _state.Under(_pair, scope)) known[entry.Path] = entry;
        }
        var busy = new List<string>();

        // What this pass has to do, so the progress bar knows where the end is. Files that turn out to
        // have only moved come off the list below.
        var newFolders = local.Values.Count(l => l.IsDirectory && known.GetValueOrDefault(l.Path) is not { IsDirectory: true });
        var pending = local.Values.Where(l => !l.IsDirectory && (!known.TryGetValue(l.Path, out var e)
            || e.IsDirectory || e.Size != l.Size || e.ModifiedTicks != l.ModifiedTicks)).ToList();
        _sentBefore = 0;
        if (newFolders + pending.Count > 0)
            _progress = new MirrorProgress(0, pending.Count, 0, pending.Sum(l => l.Size), DateTime.UtcNow, 0, newFolders);
        if (newFolders > 0) SetStatus(MirrorState.Syncing, "Creating folders…");

        // Folders first, parents before children, so files have somewhere to go.
        foreach (var dir in local.Values.Where(l => l.IsDirectory).OrderBy(l => l.Path.Length))
        {
            cancel.ThrowIfCancellationRequested();
            if (!known.TryGetValue(dir.Path, out var entry))
            {
                try { await FolderIdAsync(dir.Path, cancel); }
                catch (DriveRejectedException e) { Log($"Skipped {dir.Path}: {e.Message}"); }
                FolderDone();
                continue;
            }
            if (!entry.IsDirectory)
            {
                // A file became a folder with the same name.
                await _drive.TrashAsync(entry.DriveId, cancel);
                _state.Remove(_pair, entry.Path);
                known.Remove(entry.Path);
                await FolderIdAsync(dir.Path, cancel);
                FolderDone();
            }
            else if (NameDiffers(entry.Path, dir.Path))
            {
                try
                {
                    await MoveAsync(entry, dir.Path, cancel);
                    Log($"Renamed {entry.Path} → {dir.Path}");
                    // What's inside has new paths, and maybe new IDs.
                    foreach (var moved in _state.Under(_pair, dir.Path)) known[moved.Path] = moved;
                }
                catch (DriveItemMissingException) { ForgetMissing(entry.Path); }
            }
        }

        // Files that moved: same size, time and checksum under a new name. Moved, not uploaded again.
        var gone = known.Values.Where(e => !e.IsDirectory && !local.ContainsKey(e.Path) && !IsUnder(e.Path, unreadable)).ToList();
        var fresh = local.Values.Where(l => !l.IsDirectory && !known.ContainsKey(l.Path)).ToList();
        foreach (var entry in gone)
        {
            var matches = fresh.Where(l => l.Size == entry.Size && l.ModifiedTicks == entry.ModifiedTicks).ToList();
            if (matches.Count > 1)
                matches = matches.Where(l => string.Equals(Path.GetFileName(l.Path), Path.GetFileName(entry.Path), StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count != 1) continue;
            var target = matches[0];
            if (entry.Md5 != null)
            {
                try
                {
                    await using var stream = OpenRead(target.Path);
                    if (await Md5Async(stream, cancel) != entry.Md5) continue;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            }
            known.Remove(entry.Path);
            fresh.Remove(target);
            try
            {
                known[target.Path] = await MoveAsync(entry, target.Path, cancel);
                Log($"Moved {entry.Path} → {target.Path}");
                if (_progress != null) _progress = _progress with { FilesTotal = _progress.FilesTotal - 1, BytesTotal = _progress.BytesTotal - target.Size };
            }
            catch (DriveItemMissingException) { _state.Remove(_pair, entry.Path); }
        }

        var listings = new Dictionary<string, ILookup<string, DriveListing>?>(PathRules.Comparer);
        var found = 0;
        foreach (var file in local.Values.Where(l => !l.IsDirectory).OrderBy(l => l.Path, StringComparer.OrdinalIgnoreCase))
        {
            cancel.ThrowIfCancellationRequested();
            known.TryGetValue(file.Path, out var entry);
            if (entry is { IsDirectory: true })
            {
                // A folder became a file with the same name.
                await _drive.TrashAsync(entry.DriveId, cancel);
                _state.Remove(_pair, entry.Path);
                foreach (var key in known.Keys.Where(k => PathRules.IsSameOrDescendant(k, entry.Path)).ToList()) known.Remove(key);
                entry = null;
            }
            if (entry != null && NameDiffers(entry.Path, file.Path))
            {
                try
                {
                    var moved = await MoveAsync(entry, file.Path, cancel);
                    Log($"Renamed {entry.Path} → {file.Path}");
                    entry = moved;
                }
                catch (DriveItemMissingException) { _state.Remove(_pair, entry.Path); entry = null; }
            }
            if (entry != null && entry.Size == file.Size && entry.ModifiedTicks == file.ModifiedTicks) continue;
            // Still being written.
            if (Math.Abs(DateTime.UtcNow.Ticks - file.ModifiedTicks) < _options.Settle.Ticks) busy.Add(file.Path);
            else
            {
                // Tried again on the next full check, in case it was fixed.
                try
                {
                    if (entry == null && full && await AlreadyThereAsync(file, listings, cancel)) found++;
                    else if (!await SendFileAsync(file.Path, entry, file.Size, cancel)) busy.Add(file.Path);
                }
                catch (DriveRejectedException e) { Log($"Skipped {file.Path}: {e.Message}"); }
            }
            FileDone(file.Size);
        }
        if (found > 0) Log($"{found:N0} {(found == 1 ? "file was" : "files were")} already in {_drive.Name}, so not uploaded again");

        var deletes = known.Values.Where(e => !local.ContainsKey(e.Path) && !IsUnder(e.Path, unreadable)).OrderBy(e => e.Path.Length).ToList();
        var deletedFiles = deletes.Count(e => !e.IsDirectory);
        // An empty folder that used to have things in it is far more likely an unplugged drive than a cleanup.
        var emptied = full && local.Count == 0 && known.Count > 0;
        if (deletes.Count > 0 && !deletesApproved && (deletedFiles > _options.DeleteLimit || emptied))
        {
            var count = Math.Max(deletedFiles, 1);
            if (full || count > _held) Log($"Holding {count} {(count == 1 ? "deletion" : "deletions")} until you approve {(count == 1 ? "it" : "them")}");
            _held = full ? count : Math.Max(_held, count);
            return busy;
        }
        if (full) _held = 0;
        var trashed = new List<string>();
        foreach (var entry in deletes)
        {
            cancel.ThrowIfCancellationRequested();
            // Trashing a folder takes everything in it along.
            if (IsUnder(entry.Path, trashed)) continue;
            await _drive.TrashAsync(entry.DriveId, cancel);
            _state.Remove(_pair, entry.Path);
            trashed.Add(entry.Path);
            Log($"Deleted {entry.Path}");
        }
        return busy;
    }

    private long _sentBefore;

    // A file already in the drive with the same name and content, say from rclone, is recorded as
    // uploaded instead of being sent again. Each folder is listed once a pass. Google only lists
    // what this app uploaded.
    private async Task<bool> AlreadyThereAsync(LocalItem file, Dictionary<string, ILookup<string, DriveListing>?> listings, CancellationToken cancel)
    {
        var parent = Parent(file.Path);
        if (!listings.TryGetValue(parent, out var listing))
        {
            try
            {
                listing = (await _drive.ListAsync(await FolderIdAsync(parent, cancel), cancel))
                    .Where(l => !l.IsFolder && l.Md5 != null).ToLookup(l => l.Name, StringComparer.Ordinal);
            }
            // The upload that follows sorts these out.
            catch (Exception e) when (e is DriveItemMissingException or DriveRejectedException) { listing = null; }
            listings[parent] = listing;
        }
        var name = Path.GetFileName(file.Path);
        var candidates = listing?[name].Where(l => l.Size == file.Size).ToList();
        if (candidates is not { Count: > 0 }) return false;
        SetStatus(MirrorState.Syncing, "Checking " + name);
        try
        {
            await using var stream = OpenRead(file.Path);
            var info = new FileInfo(Path.Combine(_root, file.Path));
            var md5 = await Md5Async(stream, cancel);
            if (candidates.FirstOrDefault(l => l.Md5 == md5) is not { } there) return false;
            _state.Put(_pair, new SyncEntry(file.Path, there.Id, false, info.Length, info.LastWriteTimeUtc.Ticks, there.Md5));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private void FolderDone()
    {
        if (_progress == null) return;
        _progress = _progress with { FoldersDone = _progress.FoldersDone + 1 };
        SetStatus(Status.State, Status.Text);
    }

    private void FileDone(long size)
    {
        if (_progress == null) return;
        _sentBefore += size;
        _progress = _progress with { FilesDone = _progress.FilesDone + 1, BytesDone = _sentBefore };
        SetStatus(Status.State, Status.Text);
    }

    // Bytes of the current file so far, on top of the files already done.
    private Action<long>? Sent(long size, long uploadSize)
    {
        if (_progress == null) return null;
        var uploadedBefore = _progress.BytesUploaded;
        _progress = _progress with { UploadStartedUtc = _progress.UploadStartedUtc ?? DateTime.UtcNow };
        return bytes =>
        {
            _progress = _progress with
            {
                BytesDone = _sentBefore + Math.Min(bytes, size),
                // A retry can report the same bytes again.
                BytesUploaded = Math.Max(_progress.BytesUploaded, uploadedBefore + Math.Clamp(bytes, 0, uploadSize))
            };
            SetStatus(Status.State, Status.Text);
        };
    }

    // False when the file is locked or vanished; the caller tries it again later.
    private async Task<bool> SendFileAsync(string path, SyncEntry? entry, long size, CancellationToken cancel)
    {
        FileStream stream;
        FileInfo info;
        try
        {
            stream = OpenRead(path);
            // Size and time as of opening. A write after this shows up as a change next time.
            info = new FileInfo(Path.Combine(_root, path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }

        await using (stream)
        {
            var name = Path.GetFileName(path);
            if (entry?.Md5 != null)
            {
                // Touched but not changed: nothing to send.
                if (await Md5Async(stream, cancel) == entry.Md5)
                {
                    _state.Put(_pair, entry with { Size = info.Length, ModifiedTicks = info.LastWriteTimeUtc.Ticks });
                    return true;
                }
                stream.Position = 0;
            }
            SetStatus(MirrorState.Syncing, "Uploading " + name);
            var uploadSize = stream.Length;
            var reportSent = Sent(size, uploadSize);
            DriveFile sent;
            if (entry != null)
            {
                try
                {
                    sent = await _drive.UpdateContentAsync(entry.DriveId, stream, name, info.LastWriteTimeUtc, reportSent, cancel);
                    Log("Updated " + path);
                }
                catch (DriveItemMissingException)
                {
                    stream.Position = 0;
                    sent = await UploadNewAsync(path, stream, info, reportSent, cancel);
                }
            }
            else sent = await UploadNewAsync(path, stream, info, reportSent, cancel);
            reportSent?.Invoke(uploadSize);
            _state.Put(_pair, new SyncEntry(path, sent.Id, false, info.Length, info.LastWriteTimeUtc.Ticks, sent.Md5));
            return true;
        }
    }

    private async Task<DriveFile> UploadNewAsync(string path, Stream stream, FileInfo info, Action<long>? reportSent, CancellationToken cancel)
    {
        var parent = Parent(path);
        try
        {
            var sent = await _drive.UploadAsync(stream, Path.GetFileName(path), await FolderIdAsync(parent, cancel), info.LastWriteTimeUtc, reportSent, cancel);
            Log("Uploaded " + path);
            return sent;
        }
        catch (DriveItemMissingException)
        {
            // Its folder was deleted in the drive. Forget it so the next pass builds it again.
            ForgetMissing(parent);
            throw new IOException($"The folder for {path} was deleted in {_drive.Name}. It will be uploaded again.");
        }
    }

    private void ForgetMissing(string path)
    {
        if (path == "") _state.Forget(_pair);
        else _state.Remove(_pair, path);
        lock (_lock) _full = true;
    }

    // Creates any missing folders on the way down.
    private async Task<string> FolderIdAsync(string path, CancellationToken cancel)
    {
        if (path == "") return _rootId;
        if (_state.Get(_pair, path) is { IsDirectory: true } entry) return entry.DriveId;
        var parentId = await FolderIdAsync(Parent(path), cancel);
        var id = await _drive.CreateFolderAsync(Path.GetFileName(path), parentId, cancel);
        _state.Put(_pair, new SyncEntry(path, id, true));
        Log("Created folder " + path);
        return id;
    }

    // Returns the entry as it is now. Where IDs are paths, it and everything in it get new ones.
    private async Task<SyncEntry> MoveAsync(SyncEntry entry, string to, CancellationToken cancel)
    {
        var id = await _drive.MoveAsync(entry.DriveId, Path.GetFileName(to), await FolderIdAsync(Parent(to), cancel), cancel);
        _state.Move(_pair, entry.Path, to, id == entry.DriveId ? null : (entry.DriveId, id));
        return entry with { Path = to, DriveId = id };
    }

    private void Scan(string scope, Dictionary<string, LocalItem> local, List<string> unreadable)
    {
        if (scope != "" && (_excludes.IsExcluded(scope) || IsSkipped(scope))) return;
        var pending = new Stack<(DirectoryInfo Dir, string Path)>();
        if (scope == "") pending.Push((new DirectoryInfo(_root), ""));
        else
        {
            var full = Path.Combine(_root, scope);
            FileSystemInfo info = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            Add(local, scope, info);
            if (info is DirectoryInfo dir) pending.Push((dir, scope));
        }

        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0, RecurseSubdirectories = false };
        while (pending.TryPop(out var next))
        {
            List<FileSystemInfo> children;
            try { children = next.Dir.EnumerateFileSystemInfos("*", options).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (next.Path == "") throw new IOException($"{_root} can't be read, so nothing was changed in {_drive.Name}. {e.Message}", e);
                // Never delete what we couldn't look at.
                unreadable.Add(next.Path);
                continue;
            }
            foreach (var child in children)
            {
                var path = next.Path == "" ? child.Name : Path.Combine(next.Path, child.Name);
                // Links and junctions point elsewhere; they aren't part of this folder.
                if (_excludes.IsExcluded(path) || child.Attributes.HasFlag(FileAttributes.ReparsePoint) || IsSkipped(path)) continue;
                Add(local, path, child);
                if (child is DirectoryInfo dir) pending.Push((dir, path));
            }
        }
    }

    private static void Add(Dictionary<string, LocalItem> local, string path, FileSystemInfo info) =>
        local[path] = info is FileInfo file
            ? new LocalItem(path, false, file.Length, file.LastWriteTimeUtc.Ticks)
            : new LocalItem(path, true, 0, 0);

    // Drops paths already covered by a folder in the list.
    private static List<string> Collapse(IEnumerable<string> paths)
    {
        var kept = new List<string>();
        foreach (var path in paths.Select(p => p == "." ? "" : p).Distinct(PathRules.Comparer).OrderBy(p => p.Length))
        {
            if (path == "") return [""];
            if (!IsUnder(path, kept)) kept.Add(path);
        }
        return kept;
    }

    private static bool IsUnder(string path, List<string> folders) => folders.Any(f => PathRules.IsSameOrDescendant(path, f));
    private bool IsSkipped(string path) => _options.SkippedFolders.Any(f => PathRules.IsSameOrDescendant(path, f));
    private static string Parent(string path) => Path.GetDirectoryName(path) ?? "";
    private static bool NameDiffers(string a, string b) => !string.Equals(Path.GetFileName(a), Path.GetFileName(b), StringComparison.Ordinal);

    // Read-only, and refuses files another program is still writing. Others may still rename or
    // delete it mid-upload (Syncthing does); the next pass sorts that out.
    private FileStream OpenRead(string path) =>
        new(Path.Combine(_root, path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, useAsync: true);

    private static async Task<string> Md5Async(Stream stream, CancellationToken cancel) =>
        Convert.ToHexStringLower(await MD5.HashDataAsync(stream, cancel));

    private void StartWatcher()
    {
        if (!_options.Watch || _watcher != null && !_watcherBroken) return;
        StopWatcher();
        _watcherBroken = false;
        var watcher = new FileSystemWatcher(_root)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        watcher.Created += OnChanged;
        watcher.Changed += OnChanged;
        watcher.Deleted += OnChanged;
        watcher.Renamed += OnRenamed;
        watcher.Error += OnError;
        watcher.EnableRaisingEvents = true;
        _watcher = watcher;
    }

    private void StopWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    private string Relative(string fullPath) => Path.GetRelativePath(_root, fullPath);

    private void OnChanged(object? sender, FileSystemEventArgs e)
    {
        // A folder "changes" whenever something in it does; the child's own event covers that.
        if (e.ChangeType == WatcherChangeTypes.Changed && Directory.Exists(e.FullPath)) return;
        lock (_lock) { _dirty.Add(Relative(e.FullPath)); _lastEventUtc = DateTime.UtcNow; }
        _wake.Release();
    }

    private void OnRenamed(object? sender, RenamedEventArgs e)
    {
        lock (_lock) { _renames.Add((Relative(e.OldFullPath), Relative(e.FullPath))); _lastEventUtc = DateTime.UtcNow; }
        _wake.Release();
    }

    // Too many changes at once, or the folder went away. Fall back to comparing everything.
    // The worker builds a new watcher on its next pass.
    private void OnError(object? sender, ErrorEventArgs e)
    {
        lock (_lock) _full = true;
        _watcherBroken = true;
        _wake.Release();
    }

    private void SetStatus(MirrorState state, string text)
    {
        Status = new MirrorStatus(state, text, _held, _lastSyncUtc, _progress, _retryAtUtc);
        StatusChanged?.Invoke(this);
    }

    private void Log(string text) => Logged?.Invoke(this, text);

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _wake.Dispose();
    }
}
