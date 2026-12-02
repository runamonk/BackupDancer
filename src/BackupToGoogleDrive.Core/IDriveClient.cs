namespace BackupToGoogleDrive.Core;

// Md5 is the checksum of the uploaded bytes, lower-case hex.
public sealed record DriveFile(string Id, string? Md5);

// Everything the mirror asks of OneDrive. Tests use an in-memory fake.
public interface IDriveClient
{
    // A null parent is the top of OneDrive. Names are unique in a folder, so an existing folder
    // with that name is reused rather than duplicated.
    Task<string> CreateFolderAsync(string name, string? parentId, CancellationToken cancel);
    Task<DriveFile> UploadAsync(Stream content, string name, string parentId, DateTime modifiedUtc, CancellationToken cancel);
    Task<DriveFile> UpdateContentAsync(string id, Stream content, string name, DateTime modifiedUtc, CancellationToken cancel);
    // Renames and moves in one call; nothing is uploaded again.
    Task MoveAsync(string id, string name, string parentId, CancellationToken cancel);
    // Goes to the recycle bin, never deleted for good. Missing items are ignored.
    Task TrashAsync(string id, CancellationToken cancel);
    // False when the item is gone or in the recycle bin.
    Task<bool> ExistsAsync(string id, CancellationToken cancel);
}

// Someone deleted it in OneDrive. The mirror uploads it again.
public sealed class DriveItemMissingException(string id) : IOException($"OneDrive item {id} no longer exists.");

// OneDrive won't take this one item (a name it doesn't allow, a file too big). It's skipped; the rest carry on.
public sealed class DriveRejectedException(string message) : IOException(message);
