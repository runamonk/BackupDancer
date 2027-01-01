using BackupDancer.Core;
using Google.Apis.Auth.OAuth2.Responses;

namespace BackupDancer.Tests;

public sealed class GoogleAccountTests
{
    [Fact]
    public async Task ExistingClientAndTokenTakePriorityAndUsePkce()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var account = new GoogleAccount(directory.FullName);
            var original = account.ClientId;
            Assert.Equal(account.HasBuiltInClient, account.HasClient);
            Assert.Null(await account.LoadAsync(TestContext.Current.CancellationToken));
            account.SetClient("""{"installed":{"client_id":"custom","client_secret":"test-only"}}""");
            Assert.Equal("custom", account.ClientId);
            using var flow = account.Flow();
            var request = flow.CreateAuthorizationCodeRequest("http://127.0.0.1:1234/", out var verifier);
            var url = request.Build().AbsoluteUri;
            Assert.False(string.IsNullOrEmpty(verifier));
            Assert.Contains("code_challenge_method=S256", url);
            Assert.Contains("code_challenge=", url);
            Assert.DoesNotContain(verifier, url);
            Assert.Equal("https://www.googleapis.com/auth/drive.file", request.Scope);

            await flow.DataStore.StoreAsync("user", new TokenResponse { RefreshToken = "existing" });
            var credential = await new GoogleAccount(directory.FullName).LoadAsync(TestContext.Current.CancellationToken);
            Assert.Equal("existing", credential?.Token.RefreshToken);
            if (account.HasBuiltInClient)
            {
                account.UseBuiltInClient();
                Assert.Equal(original, account.ClientId);
                Assert.Null(await account.LoadAsync(TestContext.Current.CancellationToken));
            }
            else Assert.Throws<IOException>(account.UseBuiltInClient);
        }
        finally { directory.Delete(true); }
    }
}
