namespace BackupToGoogleDrive.Core;

// Md5 is Drive's checksum of the uploaded bytes, lower-case hex.
public sealed record DriveFile(string Id, string? Md5);

// Everything the mirror asks of Google Drive. Tests use an in-memory fake.
public interface IDriveClient
{
    // The top of My Drive. Works anywhere a parent ID goes, but this app can't look it up or check it
    // exists, because it didn't make it.
    const string Top = "root";

    // "Google Drive" or "Koofr", for messages.
    string Name { get; }

    // A null parent is the top of My Drive. Drive allows two folders with the same name, so an
    // existing one (that this app made) is reused rather than duplicated.
    Task<string> CreateFolderAsync(string name, string? parentId, CancellationToken cancel);
    // Sent is told how many bytes of this file have gone so far, now and then.
    Task<DriveFile> UploadAsync(Stream content, string name, string parentId, DateTime modifiedUtc, Action<long>? sent, CancellationToken cancel);
    Task<DriveFile> UpdateContentAsync(string id, Stream content, string name, DateTime modifiedUtc, Action<long>? sent, CancellationToken cancel);
    // Renames and moves in one call; nothing is uploaded again. Returns the item's ID afterwards,
    // which only changes where IDs are paths (Koofr).
    Task<string> MoveAsync(string id, string name, string parentId, CancellationToken cancel);
    // Goes to Drive's trash, never deleted for good. Missing items are ignored.
    Task TrashAsync(string id, CancellationToken cancel);
    // False when the item is gone or in the trash.
    Task<bool> ExistsAsync(string id, CancellationToken cancel);
}

// Someone deleted it in Drive. The mirror uploads it again.
public sealed class DriveItemMissingException(string id) : IOException($"Drive item {id} no longer exists.");

// Drive won't take this one item. It's skipped; the rest carry on.
public sealed class DriveRejectedException(string message) : IOException(message);
