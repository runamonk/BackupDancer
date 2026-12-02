using System.Security.Cryptography;
using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive.Tests;

// Drive in memory. Counts calls so tests can tell a move from a fresh upload.
internal sealed class FakeDrive : IDriveClient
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
    public int Uploads, Updates, Moves, Trashes;
    private int _next;

    private Item Live(string id) =>
        Items.TryGetValue(id, out var item) && !IsTrashed(item) ? item : throw new DriveItemMissingException(id);

    private bool IsTrashed(Item item)
    {
        for (Item? i = item; i != null; i = i.Parent == null ? null : Items[i.Parent])
            if (i.Trashed) return true;
        return false;
    }

    // Names OneDrive won't take.
    public readonly HashSet<string> Rejected = [];

    // Like OneDrive: names are unique in a folder, so an existing folder is reused.
    public Task<string> CreateFolderAsync(string name, string? parentId, CancellationToken cancel)
    {
        if (parentId != null) Live(parentId);
        if (Rejected.Contains(name)) throw new DriveRejectedException("Bad name " + name);
        lock (Items)
        {
            if (Items.Values.FirstOrDefault(i => i.Folder && i.Parent == parentId && i.Name == name && !IsTrashed(i)) is { } existing)
                return Task.FromResult(existing.Id);
            var item = new Item { Id = "id" + ++_next, Name = name, Parent = parentId, Folder = true };
            Items[item.Id] = item;
            return Task.FromResult(item.Id);
        }
    }

    public Task<DriveFile> UploadAsync(Stream content, string name, string parentId, DateTime modifiedUtc, CancellationToken cancel)
    {
        Live(parentId);
        if (Rejected.Contains(name)) throw new DriveRejectedException("Bad name " + name);
        Uploads++;
        var item = new Item { Id = "id" + ++_next, Name = name, Parent = parentId, Content = Read(content) };
        lock (Items) Items[item.Id] = item;
        return Task.FromResult(new DriveFile(item.Id, Md5(item.Content)));
    }

    public Task<DriveFile> UpdateContentAsync(string id, Stream content, string name, DateTime modifiedUtc, CancellationToken cancel)
    {
        var item = Live(id);
        Updates++;
        item.Content = Read(content);
        return Task.FromResult(new DriveFile(id, Md5(item.Content)));
    }

    public Task MoveAsync(string id, string name, string parentId, CancellationToken cancel)
    {
        var item = Live(id);
        Live(parentId);
        Moves++;
        item.Name = name;
        item.Parent = parentId;
        return Task.CompletedTask;
    }

    public Task TrashAsync(string id, CancellationToken cancel)
    {
        if (Items.TryGetValue(id, out var item)) { item.Trashed = true; Trashes++; }
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string id, CancellationToken cancel) =>
        Task.FromResult(Items.TryGetValue(id, out var item) && !IsTrashed(item));

    // Every live file as "folder/name" => content, under the one top-level folder.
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

    private static byte[] Read(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static string Md5(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes));
}
