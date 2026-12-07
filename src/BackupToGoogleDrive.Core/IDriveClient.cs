namespace BackupToGoogleDrive.Core;

// Md5 is the service's checksum of the uploaded bytes, lower-case hex.
public sealed record DriveFile(string Id, string? Md5);
// One thing in a folder, from ListAsync.
public sealed record DriveListing(string Id, string Name, bool IsFolder, long Size, string? Md5);

// Everything the mirror asks of a cloud service (Google Drive or Koofr). Tests use an in-memory fake.
public interface IDriveClient
{
    // The top of the service (My Drive in Google). Works anywhere a parent ID goes, but Google won't
    // let this app look it up or check it exists, because it didn't make it.
    const string Top = "root";

    // "Google Drive" or "Koofr", for messages.
    string Name { get; }

    // A null parent is the top. An existing folder with that name is reused rather than duplicated
    // (Google allows two, and only shows this app the ones it made).
    Task<string> CreateFolderAsync(string name, string? parentId, CancellationToken cancel);
    // Sent is told how many bytes of this file have gone so far, now and then.
    Task<DriveFile> UploadAsync(Stream content, string name, string parentId, DateTime modifiedUtc, Action<long>? sent, CancellationToken cancel);
    Task<DriveFile> UpdateContentAsync(string id, Stream content, string name, DateTime modifiedUtc, Action<long>? sent, CancellationToken cancel);
    // Renames and moves in one call; nothing is uploaded again. Returns the item's ID afterwards,
    // which only changes where IDs are paths (Koofr).
    Task<string> MoveAsync(string id, string name, string parentId, CancellationToken cancel);
    // Goes to the service's trash, never deleted for good. Missing items are ignored.
    Task TrashAsync(string id, CancellationToken cancel);
    // What's in a folder, or null where the service can't say. Google only shows this app what it
    // made, so it says null; Koofr lists everything, so files already there can be recognised.
    Task<IReadOnlyList<DriveListing>?> ListAsync(string folderId, CancellationToken cancel);
    // False when the item is gone or in the trash.
    Task<bool> ExistsAsync(string id, CancellationToken cancel);
}

// Someone deleted it in the service. The mirror uploads it again.
public sealed class DriveItemMissingException(string id) : IOException($"{id} no longer exists in the cloud.");

// The service won't take this one item. It's skipped; the rest carry on.
public sealed class DriveRejectedException(string message) : IOException(message);
