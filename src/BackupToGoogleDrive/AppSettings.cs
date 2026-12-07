using System.Text.Json;
using System.Text.Json.Serialization;
using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive;

internal sealed record AppSettings(bool? DarkTheme = null, string? ColorTheme = null,
    int? WindowX = null, int? WindowY = null, double? WindowWidth = null, double? WindowHeight = null,
    FolderPair[]? Folders = null, SyncSettings? Sync = null, bool Paused = false,
    bool AutoUpdateApp = true, DateTime? AppCheckUtc = null, int AppCheckHours = 24, string? LastVersion = null)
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

// Id ties the folder to what's already uploaded, so it survives the local path changing.
// DriveName is a path in the drive such as Backups/Laptop/my.files. It's only used when the folder is
// first set up; moving or renaming it in Google Drive afterwards is fine. Not in Koofr, which finds
// things by path: there a renamed folder looks deleted and everything is uploaded again.
// Skipped holds the subfolders unchecked in the tree, relative to LocalPath.
internal sealed record FolderPair(string Id, string LocalPath, string DriveName, bool Enabled = true, string[]? Skipped = null,
    Destination To = Destination.GoogleDrive);

[JsonConverter(typeof(JsonStringEnumConverter<Destination>))]
internal enum Destination { GoogleDrive, Koofr }

// Null Excludes means the defaults, so new defaults reach people who never changed them.
// FullScanMinutes is the real interval; FullScanUnit is only how it's shown (2 days, not 2880 minutes).
// Scheduled instead runs it at FullScanAt (minutes after midnight, local time) on FullScanDay, or every
// day when that's null.
// Watch off means no file watchers: only the full check, starting up and Sync now find changes.
internal sealed record SyncSettings(string[]? Excludes = null, int DeleteLimit = 100, int FullScanMinutes = 60,
    CheckUnit FullScanUnit = CheckUnit.Minutes, bool Watch = true,
    bool Scheduled = false, DayOfWeek? FullScanDay = null, int FullScanAt = 2 * 60)
{
    public MirrorOptions Options => new()
    {
        ExcludePatterns = Excludes ?? Core.Excludes.Defaults,
        DeleteLimit = DeleteLimit,
        FullScanEvery = TimeSpan.FromMinutes(Math.Max(5, FullScanMinutes)),
        Watch = Watch,
        NextFullScan = Scheduled ? now => NextScheduled(now.ToLocalTime()).ToUniversalTime() : null
    };

    public DateTime NextScheduled(DateTime nowLocal) => MirrorOptions.NextAt(nowLocal, FullScanDay, TimeSpan.FromMinutes(FullScanAt));
}

[JsonConverter(typeof(JsonStringEnumConverter<CheckUnit>))]
internal enum CheckUnit { Minutes, Hours, Days }
