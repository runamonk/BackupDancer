using System.Security.Cryptography;
using System.Text;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Drive.v3;
using Google.Apis.Json;
using Google.Apis.Util.Store;

namespace BackupDancer.Core;

// Custom client files and user tokens are encrypted for this Windows user.
// drive.file only reaches files this app made, which is all a one-way mirror needs.
public sealed class GoogleAccount(string folder)
{
    private const string Resource = "BackupDancer.GoogleDesktop.json";
    private static readonly ClientSecrets? BuiltIn = ReadBuiltIn();
    // Preserve the original token key for existing installations.
    private string User => HasCustomClient ? "user" : "desktop-" + BuiltIn?.ClientId;
    private string ClientFile => Path.Combine(folder, "client.dat");

    public bool HasCustomClient => File.Exists(ClientFile);
    public bool HasBuiltInClient => BuiltIn != null;
    public bool HasClient => HasCustomClient || HasBuiltInClient;

    private static ClientSecrets? ReadBuiltIn()
    {
        using var stream = typeof(GoogleAccount).Assembly.GetManifestResourceStream(Resource);
        return stream == null ? null : GoogleClientSecrets.FromStream(stream).Secrets;
    }

    public void UseBuiltInClient()
    {
        if (!HasBuiltInClient) throw new IOException("This build has no built-in Google client.");
        File.Delete(ClientFile);
    }

    public string? ClientId
    {
        get
        {
            try { return LoadClient()?.ClientId; }
            catch (Exception e) when (e is IOException or CryptographicException or Newtonsoft.Json.JsonException) { return null; }
        }
    }

    // The JSON Google Cloud Console gives you for a "Desktop app" OAuth client.
    public void SetClient(string json)
    {
        ClientSecrets secrets;
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            secrets = GoogleClientSecrets.FromStream(stream).Secrets;
        }
        catch (Exception e) when (e is Newtonsoft.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            throw new IOException("That isn't a Google OAuth client file. Download it from Google Cloud Console → Credentials.", e);
        }
        if (string.IsNullOrEmpty(secrets?.ClientId) || string.IsNullOrEmpty(secrets.ClientSecret))
            throw new IOException("That file has no client ID or secret. Download a \"Desktop app\" OAuth client from Google Cloud Console.");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(ClientFile, Protect(Encoding.UTF8.GetBytes(json)));
    }

    private ClientSecrets? LoadClient()
    {
        if (!HasCustomClient) return BuiltIn;
        using var stream = new MemoryStream(Unprotect(File.ReadAllBytes(ClientFile)));
        return GoogleClientSecrets.FromStream(stream).Secrets;
    }

    internal PkceGoogleAuthorizationCodeFlow Flow() => new(new GoogleAuthorizationCodeFlow.Initializer
    {
        ClientSecrets = LoadClient() ?? throw new IOException("Load your Google OAuth client file in Settings first."),
        Scopes = [DriveService.Scope.DriveFile],
        DataStore = new ProtectedDataStore(folder)
    });

    // Null when nobody has signed in on this computer yet. Never opens a browser.
    public async Task<UserCredential?> LoadAsync(CancellationToken cancel)
    {
        if (!HasClient) return null;
        var flow = Flow();
        var token = await flow.LoadTokenAsync(User, cancel);
        return token == null ? null : new UserCredential(flow, User, token);
    }

    // Opens the browser for Google's sign-in page.
    public Task<UserCredential> SignInAsync(CancellationToken cancel) =>
        new AuthorizationCodeInstalledApp(Flow(), new LocalServerCodeReceiver()).AuthorizeAsync(User, cancel);

    public async Task SignOutAsync(CancellationToken cancel)
    {
        if (await LoadAsync(cancel) is { } credential)
        {
            // Best effort; the token is forgotten here either way.
            try { await credential.RevokeTokenAsync(cancel); }
            catch (Exception e) when (e is HttpRequestException or Google.Apis.Auth.OAuth2.Responses.TokenResponseException) { }
        }
        await new ProtectedDataStore(folder).ClearAsync();
    }

    // Entropy keeps other apps using DPAPI from reading these by accident.
    // The app's old name. Changing it would make every saved sign-in unreadable.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("BackupToGoogleDrive");
    internal static byte[] Protect(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
    internal static byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);

    // Google's FileDataStore, but encrypted.
    private sealed class ProtectedDataStore(string folder) : IDataStore
    {
        private string File<T>(string key) =>
            Path.Combine(folder, "token-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(typeof(T).FullName + "-" + key)))[..16] + ".dat");

        public Task StoreAsync<T>(string key, T value)
        {
            Directory.CreateDirectory(folder);
            AtomicFile.WriteAllBytes(File<T>(key), Protect(Encoding.UTF8.GetBytes(NewtonsoftJsonSerializer.Instance.Serialize(value))));
            return Task.CompletedTask;
        }

        public Task DeleteAsync<T>(string key)
        {
            System.IO.File.Delete(File<T>(key));
            return Task.CompletedTask;
        }

        public Task<T> GetAsync<T>(string key)
        {
            var file = File<T>(key);
            if (!System.IO.File.Exists(file)) return Task.FromResult(default(T)!);
            try { return Task.FromResult(NewtonsoftJsonSerializer.Instance.Deserialize<T>(Encoding.UTF8.GetString(Unprotect(System.IO.File.ReadAllBytes(file))))); }
            // Copied from another user or computer: treat as signed out.
            catch (CryptographicException) { return Task.FromResult(default(T)!); }
        }

        public Task ClearAsync()
        {
            if (Directory.Exists(folder))
                foreach (var file in Directory.EnumerateFiles(folder, "token-*.dat")) System.IO.File.Delete(file);
            return Task.CompletedTask;
        }
    }
}
