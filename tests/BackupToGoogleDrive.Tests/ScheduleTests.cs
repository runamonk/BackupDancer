using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive.Tests;

public sealed class ScheduleTests
{
    private static readonly TimeSpan TwoAm = TimeSpan.FromHours(2);

    [Fact]
    public void SaturdayAtTwoComesRoundOnTheNextSaturday()
    {
        // 5 and 12 December 2026 are Saturdays.
        Assert.Equal(new DateTime(2026, 12, 12, 2, 0, 0), MirrorOptions.NextAt(new DateTime(2026, 12, 7, 15, 0, 0), DayOfWeek.Saturday, TwoAm));
        Assert.Equal(new DateTime(2026, 12, 5, 2, 0, 0), MirrorOptions.NextAt(new DateTime(2026, 12, 5, 1, 59, 0), DayOfWeek.Saturday, TwoAm));
        // Just done, so it's a week away, not straight away again.
        Assert.Equal(new DateTime(2026, 12, 12, 2, 0, 0), MirrorOptions.NextAt(new DateTime(2026, 12, 5, 2, 0, 0), DayOfWeek.Saturday, TwoAm));
    }

    [Fact]
    public void EveryDayIsTodayOrTomorrow()
    {
        Assert.Equal(new DateTime(2026, 12, 7, 2, 0, 0), MirrorOptions.NextAt(new DateTime(2026, 12, 7, 0, 30, 0), null, TwoAm));
        Assert.Equal(new DateTime(2026, 12, 8, 2, 0, 0), MirrorOptions.NextAt(new DateTime(2026, 12, 7, 2, 30, 0), null, TwoAm));
    }
}
