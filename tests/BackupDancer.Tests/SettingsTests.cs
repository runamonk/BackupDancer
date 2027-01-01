using System.Text.Json;

namespace BackupDancer.Tests;

public sealed class SettingsTests
{
    [Fact]
    public void JobOverridesSurviveSavingAndLeaveOtherJobsAlone()
    {
        var defaults = new SyncSettings(Excludes: ["global"], Watch: false, Scheduled: true, DeleteLimit: 7);
        var job = new JobSettings(Excludes: ["local"], Watch: true, Mode: ScanMode.Interval, Minutes: 90);
        var saved = JsonSerializer.Serialize(new FolderPair("id", "local", "remote", Job: job));
        var options = JsonSerializer.Deserialize<FolderPair>(saved)!.Job!.Resolve(defaults);
        Assert.Equal(["global", "local"], options.ExcludePatterns);
        Assert.True(options.Watch);
        Assert.Equal(7, options.DeleteLimit);
        Assert.Null(options.NextFullScan);
        Assert.Equal(TimeSpan.FromMinutes(90), options.FullScanEvery);
        var inherited = new JobSettings().Resolve(defaults);
        Assert.False(inherited.Watch);
        Assert.NotNull(inherited.NextFullScan);
        Assert.Equal(["global"], inherited.ExcludePatterns);
        var manual = (job with { UseGlobal = false, Mode = ScanMode.Manual }).Resolve(defaults);
        Assert.Equal(["local"], manual.ExcludePatterns);
        Assert.True(manual.ManualOnly);
        Assert.False(manual.Watch);
    }

    // Options holds a function for scheduled checks, which JSON can't hold. It must never be saved.
    [Fact]
    public void ScheduledSyncSettingsSaveAndLoad()
    {
        var sync = new SyncSettings(Scheduled: true, FullScanDay: DayOfWeek.Saturday, FullScanAt: 120, Watch: false);
        var json = JsonSerializer.Serialize(new AppSettings(Sync: sync));

        Assert.DoesNotContain("Options", json);
        Assert.Equal(sync, JsonSerializer.Deserialize<AppSettings>(json)!.Sync);
    }
}
