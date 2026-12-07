using System.Security.Cryptography;
using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive.Tests;

// A cloud service in memory. Counts calls so tests can tell a move from a fresh upload.
// With pathIds it acts like Koofr: an item's ID is its path, case is ignored, uploads replace a
// file of the same name, and moving onto a name that's taken replaces what was there.
internal sealed class FakeDrive(bool pathIds = false) : IDriveClient
{
    public sealed class Item
    {
        public required string Id;
        public required string Name;
        public string? Parent;
        public bool Folder;
        public bool Trashed;
        public byte[] Content = [];
    }

    public readonly Dictionary<string, Item> Items = [];
    public string Name => "Google Drive";
    public int Uploads, Updates, Moves, Trashes;
    private int _next;

    private Item Live(string id) => Find(id) ?? throw new DriveItemMissingException(id);

    private Item? Find(string id)
    {
        lock (Items)
            return pathIds
                ? Items.Values.FirstOrDefault(i => !IsTrashed(i) && string.Equals(IdOf(i), id, StringComparison.OrdinalIgnoreCase))
                : Items.TryGetValue(id, out var item) && !IsTrashed(item) ? item : null;
    }

    private string IdOf(Item item) => pathIds ? "/" + PathOf(item) : item.Id;

    private Item? Named(string? parent, string name) =>
        Items.Values.FirstOrDefault(i => i.Parent == parent && !IsTrashed(i)
            && string.Equals(i.Name, name, pathIds ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    // The top of My Drive is a null parent here. Like the real thing, it always takes things.
    private string? Parent(string? id)
    {
        if (id == null || id == IDriveClient.Top) return null;
        return Live(id).Id;
    }

    // Byte counts reported while uploading, for the progress tests.
    public readonly List<long> Reported = [];

    private bool IsTrashed(Item item)
    {
        for (Item? i = item; i != null; i = i.Parent == null ? null : Items[i.Parent])
            if (i.Trashed) return true;
        return false;
    }

    // Names the service won't take.
    public readonly HashSet<string> Rejected = [];

    // Like the real client: an existing folder with that name is reused.
    public Task<string> CreateFolderAsync(string name, string? parentId, CancellationToken cancel)
    {
        parentId = Parent(parentId);
        if (Rejected.Contains(name)) throw new DriveRejectedException("Bad name " + name);
        lock (Items)
        {
            if (Named(parentId, name) is { } existing)
            {
                if (existing.Folder) return Task.FromResult(IdOf(existing));
                if (pathIds) throw new DriveRejectedException("A file has that name");
            }
            var item = new Item { Id = "id" + ++_next, Name = name, Parent = parentId, Folder = true };
            Items[item.Id] = item;
            return Task.FromResult(IdOf(item));
        }
    }

    public Task<DriveFile> UploadAsync(Stream content, string name, string parentId, DateTime modifiedUtc, Action<long>? sent, CancellationToken cancel)
    {
        var parent = Parent(parentId);
        if (Rejected.Contains(name)) throw new DriveRejectedException("Bad name " + name);
        Uploads++;
        var item = new Item { Id = "id" + ++_next, Name = name, Parent = parent, Content = Read(content, sent) };
        lock (Items)
        {
            if (pathIds && Named(parent, name) is { } old) old.Trashed = true;
            Items[item.Id] = item;
        }
        return Task.FromResult(new DriveFile(IdOf(item), Md5(item.Content)));
    }

    public Task<DriveFile> UpdateContentAsync(string id, Stream content, string name, DateTime modifiedUtc, Action<long>? sent, CancellationToken cancel)
    {
        var item = Live(id);
        Updates++;
        item.Content = Read(content, sent);
        return Task.FromResult(new DriveFile(id, Md5(item.Content)));
    }

    public Task<string> MoveAsync(string id, string name, string parentId, CancellationToken cancel)
    {
        var item = Live(id);
        var parent = Parent(parentId);
        Moves++;
        if (pathIds && Named(parent, name) is { } taken && taken != item) { taken.Trashed = true; Trashes++; }
        item.Name = name;
        item.Parent = parent;
        return Task.FromResult(IdOf(item));
    }

    // Like Koofr in path mode; like Google (can't say) otherwise.
    public Task<IReadOnlyList<DriveListing>?> ListAsync(string folderId, CancellationToken cancel)
    {
        if (!pathIds) return Task.FromResult<IReadOnlyList<DriveListing>?>(null);
        var parent = Parent(folderId);
        lock (Items)
            return Task.FromResult<IReadOnlyList<DriveListing>?>(Items.Values.Where(i => i.Parent == parent && !IsTrashed(i))
                .Select(i => new DriveListing(IdOf(i), i.Name, i.Folder, i.Content.Length, i.Folder ? null : Md5(i.Content))).ToList());
    }

    public Task TrashAsync(string id, CancellationToken cancel)
    {
        if (Find(id) is { } item) { item.Trashed = true; Trashes++; }
        return Task.CompletedTask;
    }

    // Real Drive says the top doesn't exist too, since this app didn't make it.
    public Task<bool> ExistsAsync(string id, CancellationToken cancel) => Task.FromResult(Find(id) != null);

    private string PathOf(Item item)
    {
        var parts = new List<string>();
        for (Item? i = item; i != null; i = i.Parent == null ? null : Items[i.Parent]) parts.Insert(0, i.Name);
        return string.Join("/", parts);
    }

    // Every live file as "folder/name" => content, from the top of My Drive.
    public Dictionary<string, string> Tree()
    {
        var tree = new Dictionary<string, string>();
        lock (Items)
        foreach (var item in Items.Values.Where(i => !i.Folder && !IsTrashed(i)))
        {
            var parts = new List<string>();
            for (Item? i = item; i != null; i = i.Parent == null ? null : Items[i.Parent]) parts.Insert(0, i.Name);
            tree[string.Join("/", parts)] = System.Text.Encoding.UTF8.GetString(item.Content);
        }
        return tree;
    }

    public List<string> Folders() => Items.Values.Where(i => i.Folder && !IsTrashed(i)).Select(i =>
    {
        var parts = new List<string>();
        for (Item? f = i; f != null; f = f.Parent == null ? null : Items[f.Parent]) parts.Insert(0, f.Name);
        return string.Join("/", parts);
    }).Order().ToList();

    // Reports halfway and at the end, like chunks going up.
    private byte[] Read(Stream stream, Action<long>? sent)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.ToArray();
        if (sent != null)
        {
            sent(bytes.Length / 2);
            sent(bytes.Length);
            lock (Reported) Reported.Add(bytes.Length);
        }
        return bytes;
    }

    private static string Md5(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes));
}
