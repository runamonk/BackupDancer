using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive.Tests;

public sealed class MirrorTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "BackupToGoogleDriveTests", Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly SyncState _state;
    private readonly FakeDrive _drive = new();
    private readonly FolderMirror _mirror;
    private readonly List<string> _log = [];
    private static readonly CancellationToken None = CancellationToken.None;

    public MirrorTests()
    {
        _root = Path.Combine(_temp, "my.files");
        Directory.CreateDirectory(_root);
        _state = new SyncState(Path.Combine(_temp, "state.db"));
        _mirror = Mirror(new MirrorOptions { Settle = TimeSpan.Zero, DeleteLimit = 3 });
    }

    private FolderMirror Mirror(MirrorOptions options)
    {
        var mirror = new FolderMirror("pair", _root, "my.files", _drive, _state, options);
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

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(100);
        Assert.True(condition());
    }
}
