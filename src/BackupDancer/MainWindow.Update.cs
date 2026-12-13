using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using BackupDancer.Core;

namespace BackupDancer;

// Updates the app itself from its GitHub releases. Tag v1.2.3 and the build workflow publishes it;
// tags with a dash, such as v1.2.3-test, are pre-releases, which are never offered.
public partial class MainWindow
{
    internal static readonly string AppVersion =
        (typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0-dev").Split('+')[0];
    private const string Repo = "runamonk/BackupDancer";
    private const string UpdaterName = "BackupDancer.Updater.exe";
    private static readonly string UpdateFolder = Path.Combine(Path.GetTempPath(), "BackupDancer-update");
    private readonly DispatcherTimer _appUpdateTimer = new() { Interval = TimeSpan.FromMinutes(10) };
    private bool _checkingApp;

    private void InitializeAppUpdates()
    {
        Title = "Backup Dancer " + AppVersion;
        ToolTip.SetTip(AppUpdateButton, $"Update this app to its newest release (you have {AppVersion})");
        // Left over from the last update. The updater may still be exiting, so this is best effort.
        try { if (Directory.Exists(UpdateFolder)) Directory.Delete(UpdateFolder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // Updates only replace what the zip holds, so files from before the rename stay behind.
        if (Version.TryParse(AppVersion, out _))
            foreach (var old in Directory.GetFiles(AppContext.BaseDirectory, "BackupToGoogleDrive*"))
                try { File.Delete(old); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // It lives in the tray for weeks, so it looks at the clock every 10 minutes; GitHub is only asked
        // once AppCheckHours have passed since the last time.
        _appUpdateTimer.Tick += async (_, _) => await AutoUpdateApp();
        _appUpdateTimer.Start();
        DispatcherTimer.RunOnce(async () => await AutoUpdateApp(), TimeSpan.FromSeconds(30));
        // The first start after an update says so.
        if (Version.TryParse(_settings.LastVersion, out var last) && Version.TryParse(AppVersion, out var now) && now > last)
            DispatcherTimer.RunOnce(() => _sync.Write("", $"Updated to version {AppVersion}"), TimeSpan.FromSeconds(2));
        if (_settings.LastVersion != AppVersion) Save(_settings with { LastVersion = AppVersion });
    }

    private async void AppUpdate_Click(object? sender, RoutedEventArgs e) => await CheckForAppUpdateNow();

    internal Task CheckForAppUpdateNow() => Run(() => CheckForAppUpdate(automatic: false));

    // Something is being uploaded right now.
    private bool Syncing => _sync.Mirrors.Values.Any(m => m.Status.State is MirrorState.Syncing or MirrorState.Starting);

    // Quiet: it only speaks up in the log. Dev builds never check, and it waits for a moment when
    // nothing is being uploaded.
    private async Task AutoUpdateApp()
    {
        if (!_settings.AutoUpdateApp || !Version.TryParse(AppVersion, out _) || _quitting || Syncing) return;
        var every = TimeSpan.FromHours(Math.Max(1, _settings.AppCheckHours));
        if (_settings.AppCheckUtc is { } last && DateTime.UtcNow - last < every && last <= DateTime.UtcNow) return;
        try { await CheckForAppUpdate(automatic: true); }
        catch (Exception e) { _sync.Write("", "Couldn't update Backup Dancer itself: " + e.Message); }
    }

    private async Task CheckForAppUpdate(bool automatic)
    {
        if (!Version.TryParse(AppVersion, out var current))
        {
            ShowNotice($"This is a development build ({AppVersion}), so it doesn't update itself. Builds from a tagged release do.");
            return;
        }
        if (_checkingApp) return;
        _checkingApp = true;
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("BackupDancer/" + AppVersion);
            if (!automatic) ShowNotice("Checking for a newer version…");
            using var check = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var release = await LatestRelease(http, check.Token);
            Save(_settings with { AppCheckUtc = DateTime.UtcNow });
            var tag = release.Tag;
            if (!Version.TryParse(tag.TrimStart('v'), out var latest))
                throw new IOException($"The latest release has an unexpected version ({tag}).");
            if (latest <= current)
            {
                if (!automatic) ShowNotice($"You're on the latest version ({AppVersion}).");
                return;
            }
            var updater = Path.Combine(AppContext.BaseDirectory, UpdaterName);
            if (!File.Exists(updater))
                throw new IOException($"{UpdaterName} is missing, so this copy can't update itself. Download version {latest} from GitHub instead.");

            _sync.Write("", $"Downloading Backup Dancer {latest} (you have {AppVersion})");
            Directory.CreateDirectory(UpdateFolder);
            var zip = Path.Combine(UpdateFolder, $"BackupDancer-{latest}.zip");
            await Download(http, release.Zip, zip, release.Sha256, latest);
            // The updater runs from temp so nothing in the app folder is in use while it installs.
            var copy = Path.Combine(UpdateFolder, UpdaterName);
            File.Copy(updater, copy, true);
            _sync.Write("", $"Restarting to install version {latest}");
            Process.Start(new ProcessStartInfo(copy)
            {
                ArgumentList = { "--pid", Environment.ProcessId.ToString(), "--zip", zip,
                    "--app", Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), "--from", AppVersion, "--tray", IsVisible ? "0" : "1" }
            });
            // Stops the folders cleanly; anything half-sent goes again after the restart.
            if (Application.Current is App app) await app.QuitAsync();
        }
        catch (OperationCanceledException) { throw new IOException("GitHub didn't answer in time. Try again later."); }
        finally { _checkingApp = false; }
    }

    // The newest release: its tag, the Windows zip's address and the zip's sha256. github.com is asked
    // first, because the API allows only 60 requests an hour per address, shared with every other app
    // there. Releases list their checksums in SHA256SUMS; older ones without it go through the API.
    private static async Task<(string Tag, string Zip, string Sha256)> LatestRelease(HttpClient http, CancellationToken token)
    {
        try
        {
            // Redirects to .../releases/tag/v1.2.3.
            using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"https://github.com/{Repo}/releases/latest"), token);
            head.EnsureSuccessStatusCode();
            var tag = Uri.UnescapeDataString(head.RequestMessage!.RequestUri!.Segments[^1]);
            var download = $"https://github.com/{Repo}/releases/download/{tag}/";
            foreach (var line in (await http.GetStringAsync(download + "SHA256SUMS", token)).Split('\n'))
                if (line.Split(' ', 2, StringSplitOptions.TrimEntries) is [{ Length: 64 } sha256, var name] &&
                    name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                    return (tag, download + name.TrimStart('*'), sha256);
        }
        catch (HttpRequestException) { }

        if (DateTime.UtcNow < _apiLimitedUntil) throw ApiLimited();
        using var response = await http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", token);
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
            response.StatusCode == System.Net.HttpStatusCode.Forbidden && response.Headers.TryGetValues("X-RateLimit-Remaining", out var left) && left.FirstOrDefault() == "0")
        {
            _apiLimitedUntil = response.Headers.TryGetValues("X-RateLimit-Reset", out var reset) && long.TryParse(reset.FirstOrDefault(), out var at)
                ? DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime
                : DateTime.UtcNow + (response.Headers.RetryAfter?.Delta ?? TimeSpan.FromHours(1));
            throw ApiLimited();
        }
        response.EnsureSuccessStatusCode();
        using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var latest = release.RootElement.GetProperty("tag_name").GetString() ?? "";
        var asset = release.RootElement.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(a => a.GetProperty("name").GetString()?.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase) == true);
        if (asset.ValueKind == JsonValueKind.Undefined) throw new IOException($"Release {latest} has no Windows download.");
        var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
        if (digest == null || !digest.StartsWith("sha256:", StringComparison.Ordinal))
            throw new IOException($"Release {latest} has no checksum, so it can't be verified.");
        return (latest, asset.GetProperty("browser_download_url").GetString()!, digest["sha256:".Length..]);
    }

    // GitHub asked to wait; until then the API isn't asked at all.
    private static DateTime _apiLimitedUntil;
    private static IOException ApiLimited() =>
        new($"No update check this time; GitHub asked to wait until {_apiLimitedUntil.ToLocalTime():t}. Nothing's wrong.");

    private async Task Download(HttpClient http, string url, string zip, string sha256, Version version)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var output = File.Create(zip))
            {
                var buffer = new byte[81920];
                long received = 0;
                var shown = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    hash.AppendData(buffer, 0, read);
                    received += read;
                    var percent = total > 0 ? (int)(received * 100 / total) : 0;
                    if (percent == shown) continue;
                    shown = percent;
                    StatusText.Text = $"Downloading version {version}… {percent}%";
                }
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The download didn't match its checksum, so it was thrown away. Try again later.");
        }
        catch
        {
            try { File.Delete(zip); } catch (IOException) { }
            throw;
        }
    }
}
