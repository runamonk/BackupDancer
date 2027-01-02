using System.Collections.Concurrent;
using System.Net;
using Google;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Upload;
using Microsoft.Win32;
using DriveData = Google.Apis.Drive.v3.Data;

namespace BackupDancer.Core;

public sealed class GoogleDriveClient(DriveService service) : IDriveClient
{
    private const string FolderType = "application/vnd.google-apps.folder";

    public static GoogleDriveClient Create(Google.Apis.Http.IConfigurableHttpClientInitializer credential) =>
        new(new DriveService(new BaseClientService.Initializer { HttpClientInitializer = credential, ApplicationName = "BackupDancer" }));

    public async Task<string> AccountEmailAsync(CancellationToken cancel)
    {
        var request = service.About.Get();
        request.Fields = "user(emailAddress)";
        return (await Retry(() => request.ExecuteAsync(cancel), cancel)).User.EmailAddress;
    }

    // Folders made since the app started. Nothing else can be inside them yet, so there's no point
    // looking before making a folder in one; that halves the calls on a first upload.
    private readonly ConcurrentDictionary<string, bool> _made = new();

    public async Task<string> CreateFolderAsync(string name, string? parentId, CancellationToken cancel)
    {
        if (parentId == null || !_made.ContainsKey(parentId))
        {
            // drive.file only lists folders this app made, so this never picks up one of yours.
            var find = service.Files.List();
            find.Q = $"name = '{Quote(name)}' and '{parentId ?? "root"}' in parents and mimeType = '{FolderType}' and trashed = false";
            find.Fields = "files(id)";
            find.PageSize = 1;
            if ((await Retry(() => find.ExecuteAsync(cancel), cancel)).Files?.FirstOrDefault() is { } existing) return existing.Id;
        }

        var request = service.Files.Create(new DriveData.File
        {
            Name = name, MimeType = FolderType, Parents = parentId == null ? null : [parentId]
        });
        request.Fields = "id";
        var id = (await Retry(() => request.ExecuteAsync(cancel), cancel, parentId)).Id;
        _made[id] = true;
        return id;
    }

    private static string Quote(string value) => value.Replace(@"\", @"\\").Replace("'", @"\'");

    public async Task<DriveFile> UploadAsync(Stream content, string name, string parentId, DateTime modifiedUtc, Action<long>? sent, CancellationToken cancel)
    {
        var request = service.Files.Create(new DriveData.File
        {
            Name = name, Parents = [parentId], ModifiedTimeDateTimeOffset = modifiedUtc
        }, content, ContentType(name));
        request.Fields = "id, md5Checksum";
        Track(request, sent);
        // A 404 here means the parent folder was deleted in Drive.
        await Retry(async () => { content.Position = 0; return Check(await request.UploadAsync(cancel)); }, cancel, parentId);
        return new DriveFile(request.ResponseBody.Id, request.ResponseBody.Md5Checksum);
    }

    public async Task<DriveFile> UpdateContentAsync(string id, Stream content, string name, DateTime modifiedUtc, Action<long>? sent, CancellationToken cancel)
    {
        var request = service.Files.Update(new DriveData.File { ModifiedTimeDateTimeOffset = modifiedUtc }, id, content, ContentType(name));
        request.Fields = "id, md5Checksum";
        Track(request, sent);
        await Retry(async () => { content.Position = 0; return Check(await request.UploadAsync(cancel)); }, cancel, id);
        return new DriveFile(request.ResponseBody.Id, request.ResponseBody.Md5Checksum);
    }

    // Progress comes once per chunk. 4 MB (rather than the default 10) moves the bar every few seconds
    // on a home connection, for one extra round trip per chunk.
    private static void Track<T>(ResumableUpload<DriveData.File, T> request, Action<long>? sent)
    {
        request.ChunkSize = 16 * ResumableUpload.MinimumChunkSize;
        if (sent != null) request.ProgressChanged += p => sent(p.BytesSent);
    }

    public string Name => "Google Drive";

    public async Task<IReadOnlyList<DriveListing>> ListAsync(string folderId, CancellationToken cancel)
    {
        var request = service.Files.List();
        request.Q = $"'{Quote(folderId)}' in parents and trashed = false";
        request.Fields = "nextPageToken, files(id, name, mimeType, size, md5Checksum)";
        request.OrderBy = "createdTime";
        request.PageSize = 1000;
        var items = new List<DriveListing>();
        do
        {
            var page = await Retry(() => request.ExecuteAsync(cancel), cancel, folderId);
            items.AddRange((page.Files ?? []).Select(f => new DriveListing(f.Id, f.Name, f.MimeType == FolderType, f.Size ?? 0, f.Md5Checksum)));
            request.PageToken = page.NextPageToken;
        } while (request.PageToken != null);
        return items;
    }

    public async Task<string> MoveAsync(string id, string name, string parentId, CancellationToken cancel)
    {
        var get = service.Files.Get(id);
        get.Fields = "parents";
        var parents = (await Retry(() => get.ExecuteAsync(cancel), cancel, id)).Parents ?? [];
        var update = service.Files.Update(new DriveData.File { Name = name }, id);
        update.Fields = "id";
        if (!parents.Contains(parentId))
        {
            update.AddParents = parentId;
            update.RemoveParents = string.Join(",", parents);
        }
        await Retry(() => update.ExecuteAsync(cancel), cancel, id);
        return id;
    }

    public async Task TrashAsync(string id, CancellationToken cancel)
    {
        var request = service.Files.Update(new DriveData.File { Trashed = true }, id);
        request.Fields = "id";
        try { await Retry(() => request.ExecuteAsync(cancel), cancel, id); }
        catch (DriveItemMissingException) { } // Already gone.
    }

    public async Task<bool> ExistsAsync(string id, CancellationToken cancel)
    {
        var request = service.Files.Get(id);
        request.Fields = "id, trashed";
        try { return (await Retry(() => request.ExecuteAsync(cancel), cancel, id)).Trashed != true; }
        catch (DriveItemMissingException) { return false; }
    }

    private static object Check(IUploadProgress progress) =>
        progress.Status == UploadStatus.Completed ? progress : throw progress.Exception ?? new IOException("The upload did not finish.");

    // Drive asks clients to back off on rate limits and server hiccups. A 404 means someone deleted it in Drive.
    private static async Task<T> Retry<T>(Func<Task<T>> call, CancellationToken cancel, string? id = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await call(); }
            catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.NotFound && id != null)
            {
                throw new DriveItemMissingException(id);
            }
            catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.BadRequest)
            {
                throw new DriveRejectedException(e.Error?.Message ?? e.Message);
            }
            catch (Exception e) when (attempt < 6 && IsTransient(e))
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)) + TimeSpan.FromMilliseconds(Random.Shared.Next(1000)), cancel);
            }
        }
    }

    private static bool IsTransient(Exception e) => e switch
    {
        GoogleApiException api => api.HttpStatusCode is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
            || api.HttpStatusCode == HttpStatusCode.Forbidden && api.Error?.Errors?.Any(r => r.Reason is "rateLimitExceeded" or "userRateLimitExceeded") == true,
        HttpRequestException => true,
        TaskCanceledException t => !t.CancellationToken.IsCancellationRequested,
        _ => false
    };

    // Windows knows the type of most extensions; Drive and the phone apps use it to pick a viewer.
    internal static string ContentType(string name)
    {
        var extension = Path.GetExtension(name);
        if (extension.Length > 1)
        {
            using var key = Registry.ClassesRoot.OpenSubKey(extension);
            if (key?.GetValue("Content Type") is string type && type.Contains('/')) return type;
        }
        return "application/octet-stream";
    }
}
