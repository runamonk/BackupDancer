using BackupDancer.Core;

namespace BackupDancer.Tests;

// Every test runs twice: Google Drive style IDs, and Koofr style where the ID is the path.
public sealed class IdMirrorTests() : MirrorTests(pathIds: false);
public sealed class PathMirrorTests() : MirrorTests(pathIds: true);

public abstract class MirrorTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "BackupDancerTests", Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly SyncState _state;
    private readonly FakeDrive _drive;
    private readonly bool _pathIds;
    private readonly FolderMirror _mirror;
    private readonly List<string> _log = [];
    private static readonly CancellationToken None = CancellationToken.None;

    protected MirrorTests(bool pathIds)
    {
        _drive = new FakeDrive(pathIds);
        _pathIds = pathIds;
        _root = Path.Combine(_temp, "my.files");
        Directory.CreateDirectory(_root);
        _state = new SyncState(Path.Combine(_temp, "state.db"));
        _mirror = Mirror(new MirrorOptions { Settle = TimeSpan.Zero, DeleteLimit = 3 });
    }

    private FolderMirror Mirror(MirrorOptions options, string driveName = "my.files")
    {
        var mirror = new FolderMirror("pair", _root, driveName, _drive, _state, options);
        mirror.Logged += (_, line) => { lock (_log) _log.Add(line); };
        return mirror;
    }

    public void Dispose()
    {
        _mirror.Dispose();
        _state.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_temp, true); } catch (IOException) { }
    }

    // Old timestamps, so nothing looks like it is still being written.
    private void Write(string path, string text, int minutesAgo = 10)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddMinutes(-minutesAgo));
    }

    private Task<List<string>> Full(bool approve = false) => _mirror.SyncAsync([], null, approve, None);
    private Task<List<string>> Changed(params string[] paths) => _mirror.SyncAsync([], paths, false, None);
    private Task<List<string>> Renamed(string from, string to) => _mirror.SyncAsync([(from, to)], [], false, None);

    [Fact]
    public async Task FirstPassUploadsEverythingExceptExcludes()
    {
        Write("a.txt", "a");
        Write(@"docs\b.txt", "b");
        Write(@"docs\deep\c.txt", "c");
        Write(@".stversions\old.txt", "x");
        Write(".syncthing.d.txt.tmp", "x");
        Write("e.sync-conflict-20260101-120000-ABCDEF.txt", "x");
        Directory.CreateDirectory(Path.Combine(_root, "empty"));

        await Full();

        Assert.Equal(new Dictionary<string, string>
        {
            ["my.files/a.txt"] = "a", ["my.files/docs/b.txt"] = "b", ["my.files/docs/deep/c.txt"] = "c"
        }, _drive.Tree());
        Assert.Equal(["my.files", "my.files/docs", "my.files/docs/deep", "my.files/empty"], _drive.Folders());
    }

    [Fact]
    public async Task SecondPassSendsNothing()
    {
        Write("a.txt", "a");
        Write(@"docs\b.txt", "b");
        await Full();
        var uploads = _drive.Uploads;

        await Full();

        Assert.Equal(uploads, _drive.Uploads);
        Assert.Equal(0, _drive.Updates + _drive.Moves + _drive.Trashes);
    }

    [Fact]
    public async Task ChangedFileReplacesItsContent()
    {
        Write("a.txt", "a");
        await Full();

        Write("a.txt", "changed", minutesAgo: 5);
        await Changed("a.txt");

        Assert.Equal(1, _drive.Uploads);
        Assert.Equal(1, _drive.Updates);
        Assert.Equal("changed", _drive.Tree()["my.files/a.txt"]);
    }

    [Fact]
    public async Task TouchedFileWithSameContentSendsNothing()
    {
        Write("a.txt", "a");
        await Full();

        File.SetLastWriteTimeUtc(Path.Combine(_root, "a.txt"), DateTime.UtcNow.AddMinutes(-1));
        await Full();
        await Full();

        Assert.Equal(1, _drive.Uploads);
        Assert.Equal(0, _drive.Updates);
    }

    [Fact]
    public async Task RenameSeenByWatcherIsAMove()
    {
        Write("a.txt", "a");
        await Full();

        File.Move(Path.Combine(_root, "a.txt"), Path.Combine(_root, "b.txt"));
        await Renamed("a.txt", "b.txt");

        Assert.Equal(1, _drive.Uploads);
        Assert.Equal(1, _drive.Moves);
        Assert.Equal(0, _drive.Trashes);
        Assert.Equal(["my.files/b.txt"], _drive.Tree().Keys);
    }

    [Fact]
    public async Task FolderRenameSeenByWatcherIsOneMove()
    {
        Write(@"photos\1.jpg", "1");
        Write(@"photos\2023\2.jpg", "2");
        await Full();

        Directory.Move(Path.Combine(_root, "photos"), Path.Combine(_root, "pictures"));
        await Renamed("photos", "pictures");

        Assert.Equal(1, _drive.Moves);
        Assert.Equal(0, _drive.Trashes);
        Assert.Equal(["my.files/pictures/1.jpg", "my.files/pictures/2023/2.jpg"], _drive.Tree().Keys.Order());
        // Nothing left over for the next pass to do.
        await Full();
        Assert.Equal(2, _drive.Uploads);
        Assert.Equal(1, _drive.Moves);
    }

    [Fact]
    public async Task MoveMissedByWatcherIsStillAMove()
    {
        Write(@"inbox\report.pdf", "pdf");
        await Full();

        Directory.CreateDirectory(Path.Combine(_root, "archive"));
        File.Move(Path.Combine(_root, @"inbox\report.pdf"), Path.Combine(_root, @"archive\report.pdf"));
        await Full();

        Assert.Equal(1, _drive.Uploads);
        Assert.Equal(1, _drive.Moves);
        Assert.Equal(["my.files/archive/report.pdf"], _drive.Tree().Keys);
    }

    [Fact]
    public async Task FolderRenamedWhileClosedMovesFilesInsteadOfUploading()
    {
        Write(@"photos\1.jpg", "1");
        Write(@"photos\2.jpg", "2");
        await Full();

        Directory.Move(Path.Combine(_root, "photos"), Path.Combine(_root, "pictures"));
        await Full();

        Assert.Equal(2, _drive.Uploads);
        Assert.Equal(2, _drive.Moves);
        Assert.Equal(["my.files/pictures/1.jpg", "my.files/pictures/2.jpg"], _drive.Tree().Keys.Order());
        Assert.Equal(["my.files", "my.files/pictures"], _drive.Folders());
    }

    // Koofr can list what's there, so files from an earlier backup (rclone, say) aren't sent again.
    // Google can't, so there everything goes up.
    [Fact]
    public async Task FilesAlreadyInTheDriveAreNotUploadedAgain()
    {
        var folder = await _drive.CreateFolderAsync("my.files", null, None);
        var docs = await _drive.CreateFolderAsync("docs", folder, None);
        await _drive.UploadAsync(new MemoryStream("same"u8.ToArray()), "a.txt", folder, DateTime.UtcNow, null, None);
        await _drive.UploadAsync(new MemoryStream("same"u8.ToArray()), "b.txt", docs, DateTime.UtcNow, null, None);
        await _drive.UploadAsync(new MemoryStream("old!"u8.ToArray()), "c.txt", folder, DateTime.UtcNow, null, None);
        _drive.Uploads = 0;
        Write("a.txt", "same");
        Write(@"docs\b.txt", "same");
        Write("c.txt", "new!");
        Write("d.txt", "d");
        MirrorProgress? progress = null;
        _mirror.StatusChanged += m => progress = m.Status.Progress ?? progress;
        await Full();

        // Same size as c.txt but different content, so the checksum catches it.
        Assert.Equal(2, _drive.Uploads);
        Assert.NotNull(progress);
        Assert.Equal(13L, progress.BytesDone);
        Assert.Equal(5L, progress.BytesUploaded);
        if (_pathIds)
        {
            Assert.Equal(new Dictionary<string, string> { ["my.files/a.txt"] = "same", ["my.files/docs/b.txt"] = "same", ["my.files/c.txt"] = "new!", ["my.files/d.txt"] = "d" },
                _drive.Tree());
            Assert.Contains(_log, l => l.Contains("2 files were already in"));
        }

        // From then on they're tracked like anything else.
        Write("a.txt", "edit", minutesAgo: 5);
        await Changed("a.txt");
        Assert.Equal(1, _drive.Updates);
    }

    // Where IDs are paths, a folder rename changes every ID inside it.
    [Fact]
    public async Task FilesInARenamedFolderCanStillBeUpdated()
    {
        Write(@"photos\1.jpg", "1");
        await Full();

        Directory.Move(Path.Combine(_root, "photos"), Path.Combine(_root, "pictures"));
        await Renamed("photos", "pictures");
        Write(@"pictures\1.jpg", "new", minutesAgo: 5);
        await Changed(@"pictures\1.jpg");

        Assert.Equal(1, _drive.Uploads);
        Assert.Equal(1, _drive.Updates);
        Assert.Equal(new Dictionary<string, string> { ["my.files/pictures/1.jpg"] = "new" }, _drive.Tree());
    }

    [Fact]
    public async Task CaseOnlyRenameRenamesInDrive()
    {
        Write("readme.txt", "r");
        await Full();

        File.Move(Path.Combine(_root, "readme.txt"), Path.Combine(_root, "README.txt"));
        await Full();

        Assert.Equal(["my.files/README.txt"], _drive.Tree().Keys);
        Assert.Equal(1, _drive.Uploads);
    }

    [Fact]
    public async Task DeletedFileAndFolderGoToTrash()
    {
        Write("a.txt", "a");
        Write(@"old\b.txt", "b");
        Write("keep.txt", "k");
        await Full();

        File.Delete(Path.Combine(_root, "a.txt"));
        Directory.Delete(Path.Combine(_root, "old"), true);
        await Changed("a.txt", "old");

        Assert.Equal(["my.files/keep.txt"], _drive.Tree().Keys);
        // The folder took its file with it.
        Assert.Equal(2, _drive.Trashes);
    }

    [Fact]
    public async Task ManyDeletesWaitForApproval()
    {
        for (var i = 0; i < 5; i++) Write($@"batch\{i}.txt", "x");
        Write("keep.txt", "k");
        await Full();

        Directory.Delete(Path.Combine(_root, "batch"), true);
        await Changed("batch");

        Assert.Equal(0, _drive.Trashes);
        Assert.Equal(6, _drive.Tree().Count);
        Assert.Contains(_log, l => l.StartsWith("Holding 5 deletions"));

        await Full(approve: true);

        Assert.Equal(["my.files/keep.txt"], _drive.Tree().Keys);
    }

    [Fact]
    public async Task EmptiedFolderLooksLikeAnUnpluggedDriveAndWaits()
    {
        Write("a.txt", "a");
        await Full();

        File.Delete(Path.Combine(_root, "a.txt"));
        await Full();

        Assert.Equal(0, _drive.Trashes);
        Assert.Single(_drive.Tree());
    }

    [Fact]
    public async Task MissingFolderChangesNothing()
    {
        Write("a.txt", "a");
        await Full();

        Directory.Delete(_root, true);
        await Assert.ThrowsAsync<IOException>(() => Full());

        Assert.Equal(0, _drive.Trashes);
        Assert.Single(_drive.Tree());
    }

    [Fact]
    public async Task DriveFolderTrashedInDriveIsUploadedAgain()
    {
        Write("a.txt", "a");
        await Full();

        _drive.Items.Values.Single(i => i.Parent == null).Trashed = true;
        await Full();

        Assert.Equal(["my.files/a.txt"], _drive.Tree().Keys);
        Assert.Equal(2, _drive.Uploads);
    }

    [Fact]
    public async Task FileDeletedInDriveIsUploadedAgainWhenItChanges()
    {
        Write("a.txt", "a");
        await Full();

        _drive.Items.Values.Single(i => i.Name == "a.txt").Trashed = true;
        Write("a.txt", "new", minutesAgo: 5);
        await Changed("a.txt");

        Assert.Equal("new", _drive.Tree()["my.files/a.txt"]);
    }

    [Fact]
    public async Task FileStillBeingWrittenWaits()
    {
        using var mirror = Mirror(new MirrorOptions { Settle = TimeSpan.FromMinutes(1) });
        Write("fresh.txt", "x", minutesAgo: 0);

        var busy = await mirror.SyncAsync([], null, false, None);

        Assert.Equal(["fresh.txt"], busy);
        Assert.Empty(_drive.Tree());
    }

    [Fact]
    public async Task LockedFileWaits()
    {
        Write("locked.txt", "x");
        using (new FileStream(Path.Combine(_root, "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(["locked.txt"], await Full());
        await Full();
        Assert.Single(_drive.Tree());
    }

    [Fact]
    public async Task DestinationPathIsBuiltAndShared()
    {
        var other = Path.Combine(_temp, "photos");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "p.jpg"), "p");
        File.SetLastWriteTimeUtc(Path.Combine(other, "p.jpg"), DateTime.UtcNow.AddMinutes(-10));
        Write("a.txt", "a");
        var options = new MirrorOptions { Settle = TimeSpan.Zero };
        using var first = new FolderMirror("one", _root, "Backups/Laptop/my.files", _drive, _state, options);
        using var second = new FolderMirror("two", other, " Backups / Laptop / photos ", _drive, _state, options);

        await first.SyncAsync([], null, false, None);
        await second.SyncAsync([], null, false, None);

        Assert.Equal(["Backups/Laptop/my.files/a.txt", "Backups/Laptop/photos/p.jpg"], _drive.Tree().Keys.Order());
        // One Backups and one Laptop, shared by both.
        Assert.Equal(["Backups", "Backups/Laptop", "Backups/Laptop/my.files", "Backups/Laptop/photos"], _drive.Folders());
    }

    [Fact]
    public async Task RejectedFileIsSkippedAndTheRestCarryOn()
    {
        Write("bad.txt", "x");
        Write("good.txt", "g");
        _drive.Rejected.Add("bad.txt");

        await Full();

        Assert.Equal(["my.files/good.txt"], _drive.Tree().Keys);
        Assert.Contains(_log, l => l.StartsWith("Skipped bad.txt"));

        // Fixed later (renamed, or Google Drive changed its mind): the next full check sends it.
        _drive.Rejected.Clear();
        await Full();
        Assert.Equal(2, _drive.Tree().Count);
    }

    // How Syncthing delivers a file: written under a temp name, then renamed into place.
    [Fact]
    public async Task SyncthingTempFileRenamedIntoPlaceIsUploaded()
    {
        await Full();
        Write(".syncthing.new.txt.tmp", "done");
        await Changed(".syncthing.new.txt.tmp");
        Assert.Empty(_drive.Tree());

        File.Move(Path.Combine(_root, ".syncthing.new.txt.tmp"), Path.Combine(_root, "new.txt"));
        await Renamed(".syncthing.new.txt.tmp", "new.txt");

        Assert.Equal("done", _drive.Tree()["my.files/new.txt"]);
    }

    [Fact]
    public void StateKeepsSiblingFoldersApart()
    {
        _state.Put("p", new SyncEntry("a", "1", true));
        _state.Put("p", new SyncEntry(@"a\x.txt", "2", false));
        _state.Put("p", new SyncEntry("ab", "3", true));
        _state.Put("p", new SyncEntry(@"ab\y.txt", "4", false));

        Assert.Equal(["a", @"a\x.txt"], _state.Under("p", "A").Select(e => e.Path).Order());
        _state.Move("p", "a", "c");
        Assert.Equal(["ab", @"ab\y.txt", "c", @"c\x.txt"], _state.Under("p", "").Select(e => e.Path).Order());
        _state.Remove("p", "ab");
        Assert.Equal(["c", @"c\x.txt"], _state.Under("p", "").Select(e => e.Path).Order());
    }

    [Fact]
    public async Task PreviewAndMirrorAgreeOnNestedExclusions()
    {
        Write(@"src\bin\Debug\a.txt", "1234");
        Write(@"bin\DEBUG\b.txt", "56");
        Write(@"src\bin\keep.txt", "abc");
        Write(@"src\bin\keep.pdb", "xx");
        Write("notes.txt", "z");
        var options = new MirrorOptions { ExcludePatterns = ["**/bin/Debug/**", "src/*/*.p?b"] };
        var sizes = new Dictionary<string, long>();
        var scan = new FolderSizes(_root, new Excludes(options.ExcludePatterns), None);
        Assert.Equal(4, scan.Measure((path, size) => sizes[path] = size));
        Assert.Equal(8, scan.Filtered);
        Assert.Equal(3, sizes["src"]);
        using var mirror = Mirror(options);
        await mirror.SyncAsync([], null, false, None);
        await mirror.SyncAsync([], [@"src\bin\Debug\a.txt"], false, None);
        Assert.Equal(new Dictionary<string, string>
        {
            ["my.files/src/bin/keep.txt"] = "abc", ["my.files/notes.txt"] = "z"
        }, _drive.Tree());
    }

    [Fact]
    public async Task ManualJobWaitsForSyncNow()
    {
        Write("a.txt", "a");
        using var mirror = Mirror(new MirrorOptions { ManualOnly = true, FullScanEvery = TimeSpan.FromMilliseconds(20) });
        mirror.Start();
        Assert.Equal(MirrorState.Idle, mirror.Status.State);
        Assert.Empty(_drive.Tree());
        mirror.SyncNow();
        await WaitFor(() => mirror.Status.LastSyncUtc != null);
        Assert.True(_drive.Tree().ContainsKey("my.files/a.txt"));
        Write("later.txt", "b");
        await Task.Delay(150, TestContext.Current.CancellationToken);
        await mirror.StopAsync();
        Assert.False(_drive.Tree().ContainsKey("my.files/later.txt"));
    }

    [Fact]
    public async Task WithWatchingOffChangesWaitForAFullCheck()
    {
        Write("a.txt", "a");
        using var mirror = Mirror(new MirrorOptions { Settle = TimeSpan.FromMilliseconds(200), Watch = false });
        mirror.Start();
        await WaitFor(() => mirror.Status.State == MirrorState.Idle);
        Assert.True(_drive.Tree().ContainsKey("my.files/a.txt"));

        Write("later.txt", "hello");
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        Assert.False(_drive.Tree().ContainsKey("my.files/later.txt"));

        mirror.SyncNow();
        await WaitFor(() => _drive.Tree().ContainsKey("my.files/later.txt"));
        await mirror.StopAsync();
    }

    [Fact]
    public async Task WatcherSendsChangesOnItsOwn()
    {
        using var mirror = Mirror(new MirrorOptions { Settle = TimeSpan.FromMilliseconds(200) });
        mirror.Start();
        await WaitFor(() => mirror.Status.State == MirrorState.Idle);

        Write("live.txt", "hello");
        await WaitFor(() => _drive.Tree().ContainsKey("my.files/live.txt"));

        File.Move(Path.Combine(_root, "live.txt"), Path.Combine(_root, "renamed.txt"));
        await WaitFor(() => _drive.Tree().ContainsKey("my.files/renamed.txt"));
        Assert.Equal(1, _drive.Uploads);

        File.Delete(Path.Combine(_root, "renamed.txt"));
        await WaitFor(() => _drive.Tree().Count == 0);
        await mirror.StopAsync();
    }

    [Fact]
    public async Task TopOfMyDriveWorksAndIsNeverChecked()
    {
        using var mirror = Mirror(new MirrorOptions { Settle = TimeSpan.Zero }, driveName: "");
        Write("a.txt", "a");
        Write(@"docs\b.txt", "b");
        await mirror.SyncAsync([], null, false, None);
        Assert.Equal(new Dictionary<string, string> { ["a.txt"] = "a", ["docs/b.txt"] = "b" }, _drive.Tree());

        // Drive says the top doesn't exist; that must not look like a deleted folder.
        await mirror.SyncAsync([], null, false, None);
        Assert.Equal(2, _drive.Uploads);
        Assert.DoesNotContain(_log, l => l.Contains("deleted in Google Drive"));

        File.Move(Path.Combine(_root, "a.txt"), Path.Combine(_root, "c.txt"));
        File.Delete(Path.Combine(_root, "docs", "b.txt"));
        await mirror.SyncAsync([("a.txt", "c.txt")], ["docs"], false, None);
        Assert.Equal(new Dictionary<string, string> { ["c.txt"] = "a" }, _drive.Tree());
        Assert.Equal(2, _drive.Uploads);
    }

    [Fact]
    public async Task ProgressCountsFilesAndBytes()
    {
        Write("a.txt", "aaaa");
        Write("b.txt", "bbbbbbbb");
        var seen = new List<MirrorProgress>();
        _mirror.StatusChanged += m => { if (m.Status.Progress is { } p) seen.Add(p); };
        await Full();

        Assert.All(seen, p => { Assert.Equal(2, p.FilesTotal); Assert.Equal(12, p.BytesTotal); });
        // Halfway through a file shows up, not just whole files.
        Assert.Contains(seen, p => p.FilesDone == 0 && p.BytesDone == 2 && p.BytesUploaded == 2);
        Assert.Equal((2, 12L), (seen[^1].FilesDone, seen[^1].BytesDone));
        Assert.Equal(1, seen[^1].Fraction);

        // Nothing to send: no progress at all.
        seen.Clear();
        await Full();
        Assert.Empty(seen);
    }

    [Fact]
    public async Task ProgressCountsFoldersFirst()
    {
        Write(@"a\x.txt", "x");
        Write(@"a\b\y.txt", "yy");
        Directory.CreateDirectory(Path.Combine(_root, "empty"));
        var seen = new List<(MirrorProgress Progress, string Text)>();
        _mirror.StatusChanged += m => { if (m.Status.Progress is { } p) seen.Add((p, m.Status.Text)); };
        await Full();

        Assert.All(seen, s => Assert.Equal((3, 2), (s.Progress.FoldersTotal, s.Progress.FilesTotal)));
        Assert.Contains(seen, s => s.Progress.MakingFolders && s.Progress.FoldersDone == 1 && s.Text == "Creating folders…");
        // Every folder is made before the first file goes.
        Assert.All(seen.Where(s => s.Progress.FilesDone > 0), s => Assert.False(s.Progress.MakingFolders));
        Assert.Equal(1, seen[^1].Progress.Fraction);
    }

    [Fact]
    public async Task MovedFilesComeOffTheProgress()
    {
        Write("a.txt", "aaaa");
        await Full();
        File.Move(Path.Combine(_root, "a.txt"), Path.Combine(_root, "b.txt"));
        Write("c.txt", "c");
        var seen = new List<MirrorProgress>();
        _mirror.StatusChanged += m => { if (m.Status.Progress is { } p) seen.Add(p); };
        await Full();

        // b.txt is a move, not an upload, so only c.txt is left to send and the bar still gets to the end.
        Assert.Equal((1, 1, 1L), (seen[^1].FilesDone, seen[^1].FilesTotal, seen[^1].BytesTotal));
        Assert.Equal(1, seen[^1].Fraction);
    }

    [Fact]
    public async Task UncheckedSubfoldersLeaveDriveAndComeBack()
    {
        Write("a.txt", "a");
        Write(@"photos\p.jpg", "p");
        Write(@"photos\raw\r.dng", "r");
        await Full();

        using (var skipping = Mirror(new MirrorOptions { Settle = TimeSpan.Zero, SkippedFolders = [@"photos\raw"] }))
        {
            await skipping.SyncAsync([], null, false, None);
            Assert.Equal(new Dictionary<string, string> { ["my.files/a.txt"] = "a", ["my.files/photos/p.jpg"] = "p" }, _drive.Tree());
            // Changes inside it, and renames into it, are ignored like any exclude.
            Write(@"photos\raw\new.dng", "n");
            await skipping.SyncAsync([], [@"photos\raw\new.dng"], false, None);
            Assert.Equal(2, _drive.Tree().Count);
        }

        await Full();
        Assert.Equal("n", _drive.Tree()["my.files/photos/raw/new.dng"]);
        Assert.Equal("r", _drive.Tree()["my.files/photos/raw/r.dng"]);
    }

    [Fact]
    public void TimeLeftComesFromWhatsDoneSoFar()
    {
        var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var half = new MirrorProgress(5, 10, 50L << 20, 100L << 20, start);
        Assert.Null(half.Remaining(start.AddSeconds(1)));
        Assert.Equal(TimeSpan.FromMinutes(2), half.Remaining(start.AddMinutes(2)));
        Assert.Equal(0.5, half.Fraction);
        Assert.Null(new MirrorProgress(0, 10, 0, 100, start).Remaining(start.AddMinutes(5)));
    }

    [Fact]
    public async Task RemovingDuplicatesKeepsOneOfEachAndDifferentVersions()
    {
        if (_pathIds) return; // Koofr can't have duplicates.
        async Task<string> Folder(string name, string? parent)
        {
            // Straight into the fake, because CreateFolderAsync reuses names.
            var item = new FakeDrive.Item { Id = "dup" + _drive.Items.Count, Name = name, Parent = parent, Folder = true };
            _drive.Items[item.Id] = item;
            return await Task.FromResult(item.Id);
        }
        async Task Put(string name, string text, string folder) =>
            await _drive.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)), name, folder, DateTime.UtcNow, null, None);

        var first = await Folder("my.files", null);
        var second = await Folder("my.files", null);
        await Put("a.txt", "a", first);
        await Put("a.txt", "a", first);
        await Put("a.txt", "a", second);
        await Put("b.txt", "one", first);
        await Put("b.txt", "two", second);
        await Put("c.txt", "c", await Folder("docs", second));

        var removed = await FolderMirror.RemoveDuplicatesAsync("my.files", _drive, _state, _log.Add, _ => { }, None);

        Assert.Equal((2, 1), removed);
        Assert.Equal(["my.files", "my.files/docs"], _drive.Folders());
        Assert.Equal(["my.files/a.txt", "my.files/b.txt", "my.files/b.txt", "my.files/docs/c.txt"],
            _drive.Items.Values.Where(i => !i.Folder && !i.Trashed).Select(i =>
                i.Parent == first ? "my.files/" + i.Name : "my.files/docs/" + i.Name).Order());
        Assert.Contains(_log, l => l.Contains("different versions of b.txt"));
    }

    [Fact]
    public void UploadRateUsesOnlySentBytesAndStartsWithTheFirstUpload()
    {
        var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var progress = new MirrorProgress(1, 2, 8_000, 16_000, start);
        Assert.Null(progress.UploadBytesPerSecond(start.AddMinutes(1)));

        var uploadStart = start.AddMinutes(1);
        progress = progress with { BytesUploaded = 4_000, UploadStartedUtc = uploadStart };
        Assert.Null(progress.UploadBytesPerSecond(uploadStart.AddSeconds(1)));
        Assert.Equal(1_000L, progress.UploadBytesPerSecond(uploadStart.AddSeconds(4)));
    }

    [Fact]
    public async Task ChangingTheDestinationMovesInsteadOfUploading()
    {
        Write("a.txt", "a");
        Write(@"docs\b.txt", "b");
        await Full();

        // Folder to folder: one move.
        await FolderMirror.MoveDestinationAsync("pair", "Archive/old", _drive, _state, None);
        Assert.Equal(1, _drive.Moves);
        using (var moved = Mirror(new MirrorOptions { Settle = TimeSpan.Zero }, "Archive/old"))
            await moved.SyncAsync([], null, false, None);
        Assert.Equal(new Dictionary<string, string> { ["Archive/old/a.txt"] = "a", ["Archive/old/docs/b.txt"] = "b" }, _drive.Tree());

        // Folder to the top, then back into a folder: what's inside moves piece by piece.
        await FolderMirror.MoveDestinationAsync("pair", "", _drive, _state, None);
        Assert.Equal(new Dictionary<string, string> { ["a.txt"] = "a", ["docs/b.txt"] = "b" }, _drive.Tree());
        await FolderMirror.MoveDestinationAsync("pair", "Back", _drive, _state, None);
        using (var back = Mirror(new MirrorOptions { Settle = TimeSpan.Zero }, "Back"))
            await back.SyncAsync([], null, false, None);
        Assert.Equal(new Dictionary<string, string> { ["Back/a.txt"] = "a", ["Back/docs/b.txt"] = "b" }, _drive.Tree());
        Assert.Equal(2, _drive.Uploads);

        // The moved files are still the same files.
        Write(@"docs\b.txt", "new", minutesAgo: 5);
        using (var again = Mirror(new MirrorOptions { Settle = TimeSpan.Zero }, "Back"))
            await again.SyncAsync([], null, false, None);
        Assert.Equal(1, _drive.Updates);
        Assert.Equal(2, _drive.Uploads);
    }

    [Fact]
    public async Task ScheduledFolderWaitsUnlessAFullCheckIsOwed()
    {
        Write("a.txt", "a");
        var options = new MirrorOptions { Settle = TimeSpan.Zero, Watch = false, NextFullScan = now => now.AddHours(1) };
        using (var mirror = Mirror(options))
        {
            mirror.Start();
            await Task.Delay(300);
            Assert.Empty(_drive.Tree());
            Assert.StartsWith("Next sync", mirror.Status.Text);
            Assert.Matches(@"\d", mirror.Status.Text);
        }

        // One that was missed or cut short runs on start, then waits again.
        _state.SetDue("pair", DateTime.UtcNow.AddMinutes(-1));
        using (var mirror = Mirror(options))
        {
            mirror.Start();
            await WaitFor(() => _state.Due("pair") > DateTime.UtcNow);
            Assert.Equal(["my.files/a.txt"], _drive.Tree().Keys);
        }
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(100);
        Assert.True(condition());
    }
}
