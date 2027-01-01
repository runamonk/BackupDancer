using System.Text.Json;

namespace BackupDancer.Tests;

public sealed class SettingsTests
{
    [Fact]
    public void DeveloperRulesAreOptInAndKeepSourceAndUnrelatedBinFiles()
    {
        var standard = new Core.Excludes(Core.Excludes.Defaults);
        var developer = new Core.Excludes(Core.Excludes.DeveloperDefaults);
        foreach (var path in new[] { ".git/HEAD", "web/node_modules/pkg/index.js", "src/bin/Debug/app.dll",
                     "obj/Release/app.pdb", "artifacts/app.zip", ".vs/config", "tests/TestResults/log",
                     "client/.angular/cache/x", "web/.yarn/cache/package.zip", "lib/target/release/app", "tools/foo.pyc" })
        {
            Assert.False(standard.IsExcluded(path));
            Assert.True(developer.IsExcluded(path));
        }
        foreach (var path in new[] { ".gitignore", ".github/workflows/build.yml", "tools/bin/script", "web/package-lock.json",
                     "web/.yarn/releases/yarn.js", "lib/target/source.rs", ".terraform.lock.hcl", ".env", "src/bin/tool.exe" })
            Assert.False(developer.IsExcluded(path));
    }

    [Fact]
    public void JobsFollowSelectedListsButKeepTheirOwnCheckboxes()
    {
        var initial = JsonSerializer.Deserialize<SyncSettings>("""{"Excludes":["standard"]}""")!;
        Assert.Equal(new JobSettings(), initial.NewJob());
        var defaults = initial with { StandardForNew = false, DeveloperForNew = true, DeveloperExcludes = ["dev"] };
        var job = defaults.NewJob() with { Excludes = ["local"] };
        Assert.Equal(["dev", "local"], job.Resolve(defaults).ExcludePatterns);
        var changed = defaults with { StandardForNew = true, DeveloperForNew = false, DeveloperExcludes = ["updated"] };
        var restored = JsonSerializer.Deserialize<JobSettings>(JsonSerializer.Serialize(job))!;
        Assert.Equal(["updated", "local"], restored.Resolve(changed).ExcludePatterns);
        Assert.Equal(["standard", "updated", "local"], (job with { UseGlobal = true }).Resolve(changed).ExcludePatterns);
        Assert.Equal(["local"], (job with { UseDeveloper = false }).Resolve(changed).ExcludePatterns);
        Assert.Equal(["local"], job.Resolve(changed with { DeveloperExcludes = [] }).ExcludePatterns);
        var legacy = JsonSerializer.Deserialize<JobSettings>("""{"UseGlobal":true,"Excludes":["old"]}""")!;
        Assert.Equal(["standard", "old"], legacy.Resolve(defaults).ExcludePatterns);
    }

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
