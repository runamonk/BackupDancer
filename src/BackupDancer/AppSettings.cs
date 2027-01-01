using System.Text.Json;
using System.Text.Json.Serialization;
using BackupDancer.Core;

namespace BackupDancer;

internal sealed record AppSettings(bool? DarkTheme = null, string? ColorTheme = null,
    int? WindowX = null, int? WindowY = null, double? WindowWidth = null, double? WindowHeight = null,
    FolderPair[]? Folders = null, SyncSettings? Sync = null, bool Paused = false,
    bool AutoUpdateApp = true, DateTime? AppCheckUtc = null, int AppCheckHours = 24, string? LastVersion = null)
{
    public static string Folder { get; } = DataFolder();

    // The app was called Backup to Google Drive until 1.1.0. Its settings, sign-ins and state move
    // across on the first start; if that can't happen, the old folder is used as it is.
    private static string DataFolder()
    {
#if DEBUG
        // Debug builds can be pointed at a throwaway folder, so trying things never touches the real
        // settings, sign-ins and state (or moves the old folder).
        if (Environment.GetEnvironmentVariable("BACKUPDANCER_DATA") is { Length: > 0 } scratch) return scratch;
#endif
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var folder = Path.Combine(local, "BackupDancer");
        var old = Path.Combine(local, "BackupToGoogleDrive");
        if (Directory.Exists(folder) || !Directory.Exists(old)) return folder;
        try { Directory.Move(old, folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return old; }
        return folder;
    }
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
    Destination To = Destination.GoogleDrive, JobSettings? Job = null);

[JsonConverter(typeof(JsonStringEnumConverter<ScanMode>))]
internal enum ScanMode { Inherit, Interval, Scheduled, Manual }

internal sealed record JobSettings(bool UseGlobal = true, string[]? Excludes = null, bool? Watch = null,
    ScanMode Mode = ScanMode.Inherit, int Minutes = 60, DayOfWeek? Day = null, int At = 120, bool UseDeveloper = false)
{
    public MirrorOptions Resolve(SyncSettings defaults)
    {
        var options = defaults.Options;
        return options with
        {
            ExcludePatterns = [
                .. UseGlobal ? options.ExcludePatterns : Array.Empty<string>(),
                .. UseDeveloper ? defaults.DeveloperExcludes ?? Core.Excludes.DeveloperDefaults : Array.Empty<string>(),
                .. Excludes ?? []
            ],
            Watch = Mode != ScanMode.Manual && (Watch ?? defaults.Watch),
            ManualOnly = Mode == ScanMode.Manual,
            FullScanEvery = Mode == ScanMode.Interval ? TimeSpan.FromMinutes(Math.Max(5, Minutes)) : options.FullScanEvery,
            NextFullScan = Mode switch
            {
                ScanMode.Inherit => options.NextFullScan,
                ScanMode.Scheduled => now => MirrorOptions.NextAt(now.ToLocalTime(), Day, TimeSpan.FromMinutes(At)).ToUniversalTime(),
                _ => null
            }
        };
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<Destination>))]
internal enum Destination { GoogleDrive, Koofr }

// Null Excludes means the defaults, so new defaults reach people who never changed them.
// FullScanMinutes is the real interval; FullScanUnit is only how it's shown (2 days, not 2880 minutes).
// Scheduled instead runs it at FullScanAt (minutes after midnight, local time) on FullScanDay, or every
// day when that's null.
// Watch off means no file watchers: only the full check, starting up and Sync now find changes.
// AskBeforeDeletes off lets any number of deletes through; a folder that turns up empty still waits.
internal sealed record SyncSettings(string[]? Excludes = null, int DeleteLimit = 100, int FullScanMinutes = 60,
    CheckUnit FullScanUnit = CheckUnit.Minutes, bool Watch = true,
    bool Scheduled = false, DayOfWeek? FullScanDay = null, int FullScanAt = 2 * 60, bool AskBeforeDeletes = true,
    string[]? DeveloperExcludes = null, bool StandardForNew = true, bool DeveloperForNew = false)
{
    public JobSettings NewJob() => new(UseGlobal: StandardForNew, UseDeveloper: DeveloperForNew);

    // Worked out from the settings, never saved with them.
    [JsonIgnore]
    public MirrorOptions Options => new()
    {
        ExcludePatterns = Excludes ?? Core.Excludes.Defaults,
        DeleteLimit = AskBeforeDeletes ? DeleteLimit : int.MaxValue,
        FullScanEvery = TimeSpan.FromMinutes(Math.Max(5, FullScanMinutes)),
        Watch = Watch,
        NextFullScan = Scheduled ? now => NextScheduled(now.ToLocalTime()).ToUniversalTime() : null
    };

    public DateTime NextScheduled(DateTime nowLocal) => MirrorOptions.NextAt(nowLocal, FullScanDay, TimeSpan.FromMinutes(FullScanAt));
}

[JsonConverter(typeof(JsonStringEnumConverter<CheckUnit>))]
internal enum CheckUnit { Minutes, Hours, Days }
