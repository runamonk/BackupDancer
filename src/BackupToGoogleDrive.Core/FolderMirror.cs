using System.Security.Cryptography;

namespace BackupToGoogleDrive.Core;

public enum MirrorState { Starting, Idle, Syncing, Held, Error, Stopped }

public sealed record MirrorStatus(MirrorState State, string Text, int HeldDeletes = 0, DateTime? LastSyncUtc = null);

public sealed record MirrorOptions
{
    public IReadOnlyList<string> ExcludePatterns { get; init; } = Excludes.Defaults;
    // More file deletions than this in one go wait for the user. 0 asks about every delete.
    public int DeleteLimit { get; init; } = 100;
    // How long the folder must be quiet before a batch of changes is sent.
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(3);
    // The watcher can miss things, so the whole folder is compared this often anyway.
    public TimeSpan FullScanEvery { get; init; } = TimeSpan.FromHours(1);
}

// One-way mirror of a local folder into a Google Drive folder. The watcher only says where to look;
// every change is decided by comparing the disk with what SyncState says is already in Google Drive.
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
        SetStatus(MirrorState.Starting, "Starting…");
        lock (_lock) _full = true;
        _wake.Release();
        _worker = Task.Run(() => RunAsync(_stop.Token));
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

    private async Task RunAsync(CancellationToken cancel)
    {
        var nextFull = DateTime.UtcNow;
        while (!cancel.IsCancellationRequested)
        {
            var wait = nextFull - DateTime.UtcNow;
            try
            {
                await _wake.WaitAsync(wait < TimeSpan.Zero ? TimeSpan.Zero : wait, cancel);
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
            if (full) nextFull = DateTime.UtcNow + _options.FullScanEvery;
            if (!full && dirty.Length == 0 && renames.Length == 0) continue;

            SetStatus(MirrorState.Syncing, "Syncing…");
            try
            {
                StartWatcher();
                var busy = await SyncAsync(renames, full ? null : dirty, approved, cancel);
                if (busy.Count > 0) _ = RetryLater(busy, cancel);
                _lastSyncUtc = DateTime.UtcNow;
                if (_held > 0) SetStatus(MirrorState.Held, $"{_held} {(_held == 1 ? "deletion is" : "deletions are")} waiting for you");
                else SetStatus(MirrorState.Idle, "Up to date");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                // Nothing is lost: the next full pass finds whatever this one didn't send.
                Log("Error: " + e.Message);
                SetStatus(MirrorState.Error, e.Message);
                lock (_lock) _full = true;
                nextFull = DateTime.UtcNow + TimeSpan.FromMinutes(1);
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
        if (!Directory.Exists(_root)) throw new IOException($"{_root} is missing, so nothing was changed in Google Drive.");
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
        if (id != null && check && !await _drive.ExistsAsync(id, cancel))
        {
            Log($"{_driveName} was deleted in Google Drive. Uploading everything again.");
            _state.Forget(_pair);
            id = null;
        }
        if (id == null)
        {
            // A path such as Backups/Laptop/my.files. Folders that already exist on the way are used as they are.
            foreach (var name in _driveName.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                id = await _drive.CreateFolderAsync(name, id, cancel);
            if (id == null) throw new IOException("The Google Drive folder for this folder has no name.");
            _state.SetRoot(_pair, id);
            Log($"Using {_driveName} in Google Drive");
        }
        _rootId = id;
    }

    // A rename the watcher saw: one Drive call, even for a whole folder.
    private async Task<bool> TryRenameAsync(string from, string to, CancellationToken cancel)
    {
        if (_excludes.IsExcluded(to)) return false;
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
        foreach (var scope in full ? [""] : Collapse(paths!))
        {
            Scan(scope, local, unreadable);
            foreach (var entry in _state.Under(_pair, scope)) known[entry.Path] = entry;
        }
        var busy = new List<string>();

        // Folders first, parents before children, so files have somewhere to go.
        foreach (var dir in local.Values.Where(l => l.IsDirectory).OrderBy(l => l.Path.Length))
        {
            cancel.ThrowIfCancellationRequested();
            if (!known.TryGetValue(dir.Path, out var entry))
            {
                try { await FolderIdAsync(dir.Path, cancel); }
                catch (DriveRejectedException e) { Log($"Skipped {dir.Path}: {e.Message}"); }
                continue;
            }
            if (!entry.IsDirectory)
            {
                // A file became a folder with the same name.
                await _drive.TrashAsync(entry.DriveId, cancel);
                _state.Remove(_pair, entry.Path);
                known.Remove(entry.Path);
                await FolderIdAsync(dir.Path, cancel);
            }
            else if (NameDiffers(entry.Path, dir.Path))
            {
                try
                {
                    await MoveAsync(entry, dir.Path, cancel);
                    Log($"Renamed {entry.Path} → {dir.Path}");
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
                await MoveAsync(entry, target.Path, cancel);
                known[target.Path] = entry with { Path = target.Path };
                Log($"Moved {entry.Path} → {target.Path}");
            }
            catch (DriveItemMissingException) { _state.Remove(_pair, entry.Path); }
        }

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
                    await MoveAsync(entry, file.Path, cancel);
                    Log($"Renamed {entry.Path} → {file.Path}");
                    entry = entry with { Path = file.Path };
                }
                catch (DriveItemMissingException) { _state.Remove(_pair, entry.Path); entry = null; }
            }
            if (entry != null && entry.Size == file.Size && entry.ModifiedTicks == file.ModifiedTicks) continue;
            // Still being written.
            if (Math.Abs(DateTime.UtcNow.Ticks - file.ModifiedTicks) < _options.Settle.Ticks)
            {
                busy.Add(file.Path);
                continue;
            }
            // Tried again on the next full check, in case it was fixed.
            try { if (!await SendFileAsync(file.Path, entry, cancel)) busy.Add(file.Path); }
            catch (DriveRejectedException e) { Log($"Skipped {file.Path}: {e.Message}"); }
        }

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

    // False when the file is locked or vanished; the caller tries it again later.
    private async Task<bool> SendFileAsync(string path, SyncEntry? entry, CancellationToken cancel)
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
            DriveFile sent;
            if (entry != null)
            {
                try
                {
                    sent = await _drive.UpdateContentAsync(entry.DriveId, stream, name, info.LastWriteTimeUtc, cancel);
                    Log("Updated " + path);
                }
                catch (DriveItemMissingException)
                {
                    stream.Position = 0;
                    sent = await UploadNewAsync(path, stream, info, cancel);
                }
            }
            else sent = await UploadNewAsync(path, stream, info, cancel);
            _state.Put(_pair, new SyncEntry(path, sent.Id, false, info.Length, info.LastWriteTimeUtc.Ticks, sent.Md5));
            return true;
        }
    }

    private async Task<DriveFile> UploadNewAsync(string path, Stream stream, FileInfo info, CancellationToken cancel)
    {
        var parent = Parent(path);
        try
        {
            var sent = await _drive.UploadAsync(stream, Path.GetFileName(path), await FolderIdAsync(parent, cancel), info.LastWriteTimeUtc, cancel);
            Log("Uploaded " + path);
            return sent;
        }
        catch (DriveItemMissingException)
        {
            // Its folder was deleted in Google Drive. Forget it so the next pass builds it again.
            ForgetMissing(parent);
            throw new IOException($"The folder for {path} was deleted in Google Drive. It will be uploaded again.");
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

    private async Task MoveAsync(SyncEntry entry, string to, CancellationToken cancel)
    {
        await _drive.MoveAsync(entry.DriveId, Path.GetFileName(to), await FolderIdAsync(Parent(to), cancel), cancel);
        _state.Move(_pair, entry.Path, to);
    }

    private void Scan(string scope, Dictionary<string, LocalItem> local, List<string> unreadable)
    {
        if (scope != "" && _excludes.IsExcluded(scope)) return;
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
                if (next.Path == "") throw new IOException($"{_root} can't be read, so nothing was changed in Google Drive. {e.Message}", e);
                // Never delete what we couldn't look at.
                unreadable.Add(next.Path);
                continue;
            }
            foreach (var child in children)
            {
                var path = next.Path == "" ? child.Name : Path.Combine(next.Path, child.Name);
                // Links and junctions point elsewhere; they aren't part of this folder.
                if (_excludes.IsExcluded(child.Name) || child.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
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
        if (_watcher != null && !_watcherBroken) return;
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
        Status = new MirrorStatus(state, text, _held, _lastSyncUtc);
        StatusChanged?.Invoke(this);
    }

    private void Log(string text) => Logged?.Invoke(this, text);

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _wake.Dispose();
    }
}
