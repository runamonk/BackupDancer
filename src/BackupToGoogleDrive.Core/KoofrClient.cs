using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BackupToGoogleDrive.Core;

// Koofr's REST API, as used by Koofr's own Go client (github.com/koofr/go-koofrclient).
// Koofr finds things by path, so an item's "ID" here is its path, such as /Backups/my.files/a.txt.
// Paths ignore case. Deletes go to Koofr's trash.
public sealed class KoofrClient(KoofrAccount account) : IDriveClient
{
    private const string Api = "https://app.koofr.net";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    // A big file at home upload speeds takes far longer than any sensible timeout.
    private static readonly HttpClient Uploads = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly SemaphoreSlim _signIn = new(1, 1);
    private string? _token, _mount;

    // Checks the email and app password, and returns the token later calls use.
    public static async Task<string> SignInAsync(KoofrLogin login, CancellationToken cancel)
    {
        using var response = await Http.PostAsJsonAsync($"{Api}/token", new { email = login.Email, password = login.Password }, cancel);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
            throw new IOException("Koofr didn't accept that email and app password.");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        return Property(json.RootElement, "token") is { ValueKind: JsonValueKind.String } token && token.GetString() is { Length: > 0 } text
            ? text : throw new IOException("Koofr signed in but sent no token back.");
    }

    public string Name => "Koofr";

    public async Task<string> CreateFolderAsync(string name, string? parentId, CancellationToken cancel)
    {
        var parent = PathOf(parentId);
        var path = Child(parent, name);
        using var response = await SendAsync(mount => new HttpRequestMessage(HttpMethod.Post, Files(mount, "folder", parent))
            { Content = JsonContent.Create(new { name }) }, parentId, cancel);
        if (response.StatusCode != HttpStatusCode.BadRequest) return path;
        // Koofr says 400 when the name is taken. A folder is what we wanted anyway.
        if (await InfoAsync(path, cancel) is { } info)
            return Property(info, "type")?.GetString() == "dir" ? path : throw new DriveRejectedException($"A file named {name} is in the way in Koofr.");
        throw new DriveRejectedException(await ErrorAsync(response, cancel));
    }

    public Task<DriveFile> UploadAsync(Stream content, string name, string parentId, DateTime modifiedUtc, Action<long>? sent, CancellationToken cancel) =>
        PutAsync(PathOf(parentId), name, content, modifiedUtc, sent, parentId, cancel);

    // Koofr has no "new content for this file": an upload with the same name replaces it.
    public Task<DriveFile> UpdateContentAsync(string id, Stream content, string name, DateTime modifiedUtc, Action<long>? sent, CancellationToken cancel) =>
        PutAsync(ParentOf(id), id[(id.LastIndexOf('/') + 1)..], content, modifiedUtc, sent, id, cancel);

    private async Task<DriveFile> PutAsync(string folder, string name, Stream content, DateTime modifiedUtc, Action<long>? sent, string id, CancellationToken cancel)
    {
        var start = content.Position;
        var modified = new DateTimeOffset(modifiedUtc).ToUnixTimeMilliseconds();
        using var response = await SendAsync(mount =>
        {
            content.Position = start;
            var file = new StreamContent(new Counting(content, start, sent));
            file.Headers.ContentType = new MediaTypeHeaderValue(GoogleDriveClient.ContentType(name));
            return new HttpRequestMessage(HttpMethod.Post,
                $"{Api}/content/api/v2/mounts/{mount}/files/put?path={Uri.EscapeDataString(folder)}&filename={Uri.EscapeDataString(name)}" +
                $"&info=true&overwrite=true&autorename=false&modified={modified}")
            {
                Content = new MultipartFormDataContent { { file, "file", name } }
            };
        }, id, cancel, upload: true);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new DriveRejectedException(await ErrorAsync(response, cancel));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        var saved = Property(json.RootElement, "name")?.GetString() ?? name;
        return new DriveFile(Child(folder, saved), Property(json.RootElement, "hash")?.GetString()?.ToLowerInvariant());
    }

    public async Task<string> MoveAsync(string id, string name, string parentId, CancellationToken cancel)
    {
        var to = Child(PathOf(parentId), name);
        if (to == id) return id;
        for (var attempt = 0; ; attempt++)
        {
            using var response = await SendAsync(mount => new HttpRequestMessage(HttpMethod.Put, Files(mount, "move", id))
                { Content = JsonContent.Create(new { toMountId = mount, toPath = to }) }, id, cancel);
            if (response.StatusCode != HttpStatusCode.BadRequest) return to;
            // Koofr won't move onto a name that's taken. The mirror's copy wins; the old one goes to the trash.
            var caseOnly = string.Equals(to, id, StringComparison.OrdinalIgnoreCase);
            if (attempt > 0 || caseOnly || await InfoAsync(to, cancel) == null)
                throw new DriveRejectedException(await ErrorAsync(response, cancel));
            await TrashAsync(to, cancel);
        }
    }

    public async Task TrashAsync(string id, CancellationToken cancel)
    {
        using var _ = await SendAsync(mount => new HttpRequestMessage(HttpMethod.Delete, Files(mount, "remove", id)), null, cancel);
    }

    public async Task<IReadOnlyList<DriveListing>?> ListAsync(string folderId, CancellationToken cancel)
    {
        var folder = PathOf(folderId);
        using var response = await SendAsync(mount => new HttpRequestMessage(HttpMethod.Get, Files(mount, "list", folder)), folderId, cancel);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new DriveRejectedException(await ErrorAsync(response, cancel));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        var list = new List<DriveListing>();
        if (Property(json.RootElement, "files") is not { ValueKind: JsonValueKind.Array } files) return list;
        foreach (var file in files.EnumerateArray())
        {
            if (Property(file, "name")?.GetString() is not { Length: > 0 } name) continue;
            list.Add(new DriveListing(Child(folder, name), name, Property(file, "type")?.GetString() == "dir",
                Property(file, "size")?.GetInt64() ?? 0, Property(file, "hash")?.GetString()?.ToLowerInvariant()));
        }
        return list;
    }

    public async Task<bool> ExistsAsync(string id, CancellationToken cancel) => id == IDriveClient.Top || await InfoAsync(id, cancel) != null;

    // Null when there's nothing at that path.
    private async Task<JsonElement?> InfoAsync(string path, CancellationToken cancel)
    {
        using var response = await SendAsync(mount => new HttpRequestMessage(HttpMethod.Get, Files(mount, "info", path)), null, cancel);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        return json.RootElement.Clone();
    }

    // Signs in when needed (again if the token expires), and retries when Koofr is busy or the network
    // drops. A 404 for an ID means it was deleted in Koofr. 400 and 404s for anything else are left
    // to the caller.
    private async Task<HttpResponseMessage> SendAsync(Func<string, HttpRequestMessage> make, string? id, CancellationToken cancel, bool upload = false)
    {
        var signedInAgain = false;
        for (var attempt = 0; ; attempt++)
        {
            var (token, mount) = await SessionAsync(cancel);
            HttpResponseMessage? response = null;
            try
            {
                using var request = make(mount);
                request.Headers.Authorization = new AuthenticationHeaderValue("Token", "token=" + token);
                response = await (upload ? Uploads : Http).SendAsync(request, cancel);
                if (response.StatusCode == HttpStatusCode.Unauthorized && !signedInAgain)
                {
                    signedInAgain = true;
                    _token = null;
                    response.Dispose();
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new IOException("Koofr didn't accept the saved app password. Sign in to Koofr again in Settings.");
                if (response.StatusCode == HttpStatusCode.NotFound && id != null) throw new DriveItemMissingException(id);
                if (response.StatusCode is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError)
                    throw new HttpRequestException($"Koofr said {(int)response.StatusCode}.", null, response.StatusCode);
                if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound))
                    response.EnsureSuccessStatusCode();
                return response;
            }
            catch (Exception e) when (attempt < 6 && e is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
            {
                response?.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)) + TimeSpan.FromMilliseconds(Random.Shared.Next(1000)), cancel);
            }
            catch
            {
                response?.Dispose();
                throw;
            }
        }
    }

    private async Task<(string Token, string Mount)> SessionAsync(CancellationToken cancel)
    {
        await _signIn.WaitAsync(cancel);
        try
        {
            if (_token == null)
            {
                var login = account.Load() ?? throw new IOException("Sign in to Koofr in Settings.");
                _token = await SignInAsync(login, cancel);
            }
            if (_mount == null)
            {
                // Koofr Vault and shared folders are other mounts; files live in the primary one.
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{Api}/api/v2/mounts");
                request.Headers.Authorization = new AuthenticationHeaderValue("Token", "token=" + _token);
                using var response = await Http.SendAsync(request, cancel);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
                var mounts = Property(json.RootElement, "mounts")?.EnumerateArray().ToList() ?? [];
                var primary = mounts.FirstOrDefault(m => Property(m, "isPrimary")?.ValueKind == JsonValueKind.True);
                if (primary.ValueKind == JsonValueKind.Undefined) primary = mounts.FirstOrDefault();
                _mount = primary.ValueKind == JsonValueKind.Undefined ? throw new IOException("Koofr has no storage for this account.")
                    : Property(primary, "id")?.GetString() ?? throw new IOException("Koofr sent a storage with no ID.");
            }
            return (_token, _mount);
        }
        finally { _signIn.Release(); }
    }

    private static string Files(string mount, string action, string path) =>
        $"{Api}/api/v2/mounts/{mount}/files/{action}?path={Uri.EscapeDataString(path)}";

    private static string PathOf(string? id) => id is null or IDriveClient.Top ? "/" : id;
    private static string Child(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;
    private static string ParentOf(string path) => path.LastIndexOf('/') is var at and > 0 ? path[..at] : "/";

    private static JsonElement? Property(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return null;
    }

    // Koofr's own words when it has some, e.g. {"error":{"message":"..."}}.
    private static async Task<string> ErrorAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
            if (Property(json.RootElement, "error") is { } error && Property(error, "message")?.GetString() is { Length: > 0 } message) return message;
        }
        catch (JsonException) { }
        return "Koofr refused it.";
    }

    // Reports how far through the file the upload has read. HttpClient reads a little ahead of the
    // network, so the bar leads the real thing by a few seconds.
    private sealed class Counting(Stream inner, long start, Action<long>? sent) : Stream
    {
        public override bool CanRead => true;
        // Seekable so the upload says up front how big it is.
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length - start;
        public override long Position { get => inner.Position - start; set => inner.Position = value + start; }

        public override int Read(byte[] buffer, int offset, int count) => Report(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default) =>
            Report(await inner.ReadAsync(buffer, cancel));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel) =>
            ReadAsync(buffer.AsMemory(offset, count), cancel).AsTask();

        private int Report(int read)
        {
            if (read > 0) sent?.Invoke(inner.Position - start);
            return read;
        }

        // The mirror owns the file; disposing the upload mustn't close it.
        protected override void Dispose(bool disposing) { }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => origin == SeekOrigin.Begin
            ? inner.Seek(offset + start, SeekOrigin.Begin) - start
            : inner.Seek(offset, origin) - start;
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
