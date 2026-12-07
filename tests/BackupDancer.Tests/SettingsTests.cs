using System.Text.Json;

namespace BackupDancer.Tests;

public sealed class SettingsTests
{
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
