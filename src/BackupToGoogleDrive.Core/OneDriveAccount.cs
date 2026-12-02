using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace BackupToGoogleDrive.Core;

// Signs in to a personal Microsoft account through the browser. MSAL keeps the token,
// encrypted for this Windows user, and refreshes it on its own.
public sealed class OneDriveAccount(string folder)
{
    public const string SignInAgain = "OneDrive needs you to sign in again.";
    private static readonly string[] Scopes = ["Files.ReadWrite"];
    private IPublicClientApplication? _app;
    private string? _clientId;

    private async Task<IPublicClientApplication> AppAsync(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) throw new IOException("Enter your app's client ID in Settings first.");
        if (_app != null && _clientId == clientId) return _app;
        var app = PublicClientApplicationBuilder.Create(clientId.Trim())
            .WithAuthority(AadAuthorityAudience.PersonalMicrosoftAccount)
            .WithRedirectUri("http://localhost")
            .Build();
        // DPAPI-encrypted on Windows.
        var cache = await MsalCacheHelper.CreateAsync(new StorageCreationPropertiesBuilder("msal.cache", folder).Build());
        cache.RegisterCache(app.UserTokenCache);
        _app = app;
        _clientId = clientId;
        return app;
    }

    // The signed-in email, or null. Never opens a browser.
    public async Task<string?> SignedInAsAsync(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;
        var accounts = await (await AppAsync(clientId)).GetAccountsAsync();
        return accounts.FirstOrDefault()?.Username;
    }

    // Opens the browser for Microsoft's sign-in page.
    public async Task<string> SignInAsync(string clientId, CancellationToken cancel)
    {
        var app = await AppAsync(clientId);
        var result = await app.AcquireTokenInteractive(Scopes)
            .WithUseEmbeddedWebView(false)
            .WithPrompt(Prompt.SelectAccount)
            .ExecuteAsync(cancel);
        return result.Account.Username;
    }

    public async Task SignOutAsync(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;
        var app = await AppAsync(clientId);
        foreach (var account in await app.GetAccountsAsync()) await app.RemoveAsync(account);
    }

    // For OneDriveClient: a fresh token for every request; MSAL only goes to the network when it must.
    public Func<CancellationToken, Task<string>> Tokens(string clientId) => async cancel =>
    {
        var app = await AppAsync(clientId);
        var account = (await app.GetAccountsAsync()).FirstOrDefault() ?? throw new IOException(SignInAgain);
        try { return (await app.AcquireTokenSilent(Scopes, account).ExecuteAsync(cancel)).AccessToken; }
        catch (MsalUiRequiredException e) { throw new IOException(SignInAgain, e); }
    };
}
