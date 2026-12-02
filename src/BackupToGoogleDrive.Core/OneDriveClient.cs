using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BackupToGoogleDrive.Core;

// Microsoft Graph over plain HTTP. The Graph SDK would be megabytes for these seven calls.
public sealed class OneDriveClient(Func<CancellationToken, Task<string>> tokens) : IDriveClient
{
    private const string Drive = "https://graph.microsoft.com/v1.0/me/drive";
    // Graph wants upload pieces in multiples of 320 KiB. This is 10 MiB.
    private const int Chunk = 320 * 1024 * 32;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public async Task<string> CreateFolderAsync(string name, string? parentId, CancellationToken cancel)
    {
        var parent = parentId == null ? Drive + "/root" : $"{Drive}/items/{parentId}";
        var json = new JsonObject { ["name"] = name, ["folder"] = new JsonObject(), ["@microsoft.graph.conflictBehavior"] = "fail" };
        var created = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, parent + "/children") { Content = JsonContent.Create(json) }, cancel, parentId);
        if (created.Status != HttpStatusCode.Conflict) return Check(created, parentId).Body.GetProperty("id").GetString()!;
        // Already there: use it, as long as it's a folder.
        var (_, existing) = Check(await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{parent}:/{Uri.EscapeDataString(name)}?$select=id,folder"), cancel), parentId);
        if (!existing.TryGetProperty("folder", out _)) throw new DriveRejectedException($"OneDrive already has a file called {name} where this folder goes.");
        return existing.GetProperty("id").GetString()!;
    }

    // Replaces a same-named file in OneDrive: the local copy wins.
    public Task<DriveFile> UploadAsync(Stream content, string name, string parentId, DateTime modifiedUtc, CancellationToken cancel) =>
        SendFileAsync($"{Drive}/items/{parentId}:/{Uri.EscapeDataString(name)}:", content, modifiedUtc, cancel, parentId);

    public Task<DriveFile> UpdateContentAsync(string id, Stream content, string name, DateTime modifiedUtc, CancellationToken cancel) =>
        SendFileAsync($"{Drive}/items/{id}", content, modifiedUtc, cancel, id);

    public async Task MoveAsync(string id, string name, string parentId, CancellationToken cancel)
    {
        var json = new JsonObject { ["name"] = name, ["parentReference"] = new JsonObject { ["id"] = parentId } };
        Check(await SendAsync(() => new HttpRequestMessage(HttpMethod.Patch, $"{Drive}/items/{id}") { Content = JsonContent.Create(json) }, cancel, id), id);
    }

    public async Task TrashAsync(string id, CancellationToken cancel)
    {
        var result = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, $"{Drive}/items/{id}"), cancel, id);
        if (result.Status != HttpStatusCode.NotFound) Check(result, id); // Already gone is fine.
    }

    public async Task<bool> ExistsAsync(string id, CancellationToken cancel)
    {
        var result = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Drive}/items/{id}?$select=id"), cancel, id);
        if (result.Status == HttpStatusCode.NotFound) return false;
        Check(result, id);
        return true;
    }

    // item is "items/{id}" for an existing file or "items/{parent}:/{name}:" for a new one.
    private async Task<DriveFile> SendFileAsync(string item, Stream content, DateTime modifiedUtc, CancellationToken cancel, string id)
    {
        // OneDrive's own checksum isn't MD5, so the mirror keeps its own.
        var md5 = Convert.ToHexStringLower(await MD5.HashDataAsync(content, cancel));
        var modified = new JsonObject { ["lastModifiedDateTime"] = modifiedUtc.ToString("o") };
        string fileId;
        if (content.Length == 0)
        {
            // Upload sessions can't send nothing.
            var (_, created) = Check(await SendAsync(() => new HttpRequestMessage(HttpMethod.Put, item + "/content") { Content = new ByteArrayContent([]) }, cancel, id), id);
            fileId = created.GetProperty("id").GetString()!;
            var patch = new JsonObject { ["fileSystemInfo"] = modified };
            Check(await SendAsync(() => new HttpRequestMessage(HttpMethod.Patch, $"{Drive}/items/{fileId}") { Content = JsonContent.Create(patch) }, cancel, fileId), fileId);
        }
        else
        {
            var session = new JsonObject
            {
                ["item"] = new JsonObject { ["@microsoft.graph.conflictBehavior"] = "replace", ["fileSystemInfo"] = modified }
            };
            var (_, started) = Check(await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, item + "/createUploadSession") { Content = JsonContent.Create(session) }, cancel, id), id);
            fileId = await SendPiecesAsync(started.GetProperty("uploadUrl").GetString()!, content, cancel);
        }
        return new DriveFile(fileId, md5);
    }

    private async Task<string> SendPiecesAsync(string uploadUrl, Stream content, CancellationToken cancel)
    {
        var total = content.Length;
        var buffer = new byte[Chunk];
        content.Position = 0;
        for (long start = 0; start < total;)
        {
            var read = await content.ReadAtLeastAsync(buffer.AsMemory(0, (int)Math.Min(Chunk, total - start)), (int)Math.Min(Chunk, total - start), true, cancel);
            var end = start + read - 1;
            // The upload URL carries its own permission; sending the token there is refused.
            var result = await SendAsync(() =>
            {
                var piece = new ByteArrayContent(buffer, 0, read);
                piece.Headers.ContentRange = new ContentRangeHeaderValue(start, end, total);
                return new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = piece };
            }, cancel, authorize: false);
            var (status, body) = Check(result);
            if (status is HttpStatusCode.OK or HttpStatusCode.Created) return body.GetProperty("id").GetString()!;
            start = end + 1;
        }
        throw new IOException("OneDrive didn't confirm the upload.");
    }

    // Retries what Graph asks to be retried; anything else comes back for Check to judge.
    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(Func<HttpRequestMessage> request, CancellationToken cancel,
        string? id = null, bool authorize = true)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var message = request();
            if (authorize) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens(cancel));
            HttpResponseMessage response;
            try { response = await Http.SendAsync(message, cancel); }
            catch (Exception e) when (attempt < 6 && (e is HttpRequestException || e is TaskCanceledException && !cancel.IsCancellationRequested))
            {
                await Task.Delay(Backoff(attempt, null), cancel);
                continue;
            }
            using (response)
            {
                var status = response.StatusCode;
                if (attempt < 6 && (status is HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized || (int)status >= 500))
                {
                    await Task.Delay(Backoff(attempt, response.Headers.RetryAfter), cancel);
                    continue;
                }
                var text = await response.Content.ReadAsStringAsync(cancel);
                if (text.Length == 0) return (status, default);
                try
                {
                    using var json = JsonDocument.Parse(text);
                    return (status, json.RootElement.Clone());
                }
                catch (JsonException) { return (status, default); }
            }
        }
    }

    private static TimeSpan Backoff(int attempt, RetryConditionHeaderValue? retryAfter) =>
        retryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt)) + TimeSpan.FromMilliseconds(Random.Shared.Next(1000));

    private static (HttpStatusCode Status, JsonElement Body) Check((HttpStatusCode Status, JsonElement Body) result, string? id = null)
    {
        var (status, body) = result;
        if ((int)status is >= 200 and < 300) return result;
        var message = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var text)
            ? text.GetString() : null;
        message = string.IsNullOrWhiteSpace(message) ? $"OneDrive answered {(int)status} {status}." : message;
        throw status switch
        {
            HttpStatusCode.NotFound when id != null => new DriveItemMissingException(id),
            HttpStatusCode.InsufficientStorage => new IOException("Your OneDrive is full. Nothing more can be uploaded until there's space."),
            HttpStatusCode.Unauthorized => new IOException(OneDriveAccount.SignInAgain),
            // About this one item: skip it and carry on with the rest.
            HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType
                => new DriveRejectedException(message!),
            _ => new IOException(message)
        };
    }
}
