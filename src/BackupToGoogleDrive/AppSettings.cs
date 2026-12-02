using System.Text.Json;
using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive;

internal sealed record AppSettings(bool? DarkTheme = null, string? ColorTheme = null,
    int? WindowX = null, int? WindowY = null, double? WindowWidth = null, double? WindowHeight = null,
    FolderPair[]? Folders = null, SyncSettings? Sync = null, bool Paused = false, string? OneDriveClientId = null)
{
    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BackupToGoogleDrive");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Read()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save() => AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}

// Id ties the folder to what's already in OneDrive, so it survives the local path changing.
// DriveName is a OneDrive path such as Backups/Laptop/my.files. It's only used when the folder is
// first set up; moving or renaming it in OneDrive afterwards is fine.
internal sealed record FolderPair(string Id, string LocalPath, string DriveName, bool Enabled = true);

// Null Excludes means the defaults, so new defaults reach people who never changed them.
internal sealed record SyncSettings(string[]? Excludes = null, int DeleteLimit = 100, int FullScanMinutes = 60)
{
    public MirrorOptions Options => new()
    {
        ExcludePatterns = Excludes ?? Core.Excludes.Defaults,
        DeleteLimit = DeleteLimit,
        FullScanEvery = TimeSpan.FromMinutes(Math.Max(5, FullScanMinutes))
    };
}
