using System.Security.Cryptography;
using System.Text.Json;

namespace BackupToGoogleDrive.Core;

public sealed record KoofrLogin(string Email, string Password);

// The Koofr email and app password, encrypted for this Windows user like the Google sign-in.
public sealed class KoofrAccount(string folder)
{
    private string LoginFile => Path.Combine(folder, "koofr.dat");

    // Null when nobody has signed in, or the file came from another user or computer.
    public KoofrLogin? Load()
    {
        try
        {
            // Older files spelled the keys in lower case.
            var login = JsonSerializer.Deserialize<KoofrLogin>(GoogleAccount.Unprotect(File.ReadAllBytes(LoginFile)), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return login is { Email.Length: > 0, Password.Length: > 0 } ? login : null;
        }
        catch (Exception e) when (e is IOException or CryptographicException or JsonException) { return null; }
    }

    public void Save(KoofrLogin login)
    {
        Directory.CreateDirectory(folder);
        AtomicFile.WriteAllBytes(LoginFile, GoogleAccount.Protect(JsonSerializer.SerializeToUtf8Bytes(login)));
    }

    public void Clear() => File.Delete(LoginFile);
}
