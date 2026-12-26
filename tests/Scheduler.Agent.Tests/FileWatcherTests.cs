using Scheduler.Agent.Services;
using Scheduler.Shared.Calendars;
using Xunit;

namespace Scheduler.Agent.Tests;

public sealed class FileWatcherTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"sched-watch-test-{Guid.NewGuid():N}");

    public FileWatcherTests() => Directory.CreateDirectory(_dir);

    [Fact]
    public async Task PollOnce_ExpandsDateTokens_AndRespectsQuietPeriod()
    {
        var cal = new BusinessCalendar("US_BANK", "US Bank", [new DateOnly(2026, 10, 12)]);
        var watcher = new FileWatcherService(new CalendarRegistry([cal], "US_BANK"));
        var refDate = new DateOnly(2026, 10, 13);

        var expectedName = "settlement_20261009.csv"; // biz_prev of 2026-10-13 skipping Columbus Day
        await File.WriteAllTextAsync(Path.Combine(_dir, expectedName), "id,val\n1,10");
        await File.WriteAllTextAsync(Path.Combine(_dir, "other.csv"), "ignored");

        var rule = new FileWatchRule(Guid.NewGuid(), _dir, @"^settlement_{biz_prev:yyyyMMdd}\.csv$", "US_BANK", QuietPeriodSeconds: 5);
        var t0 = DateTime.UtcNow;

        // First observation records stability timestamp; must not trigger yet
        var first = await watcher.PollOnceAsync([rule], refDate, t0);
        Assert.Empty(first);

        // After quiet period elapses with unchanged size/timestamp -> triggers once
        var second = await watcher.PollOnceAsync([rule], refDate, t0.AddSeconds(6));
        Assert.Single(second);
        Assert.Equal(expectedName, second[0].FileName);

        // Subsequent poll does not re-emit the same file
        var third = await watcher.PollOnceAsync([rule], refDate, t0.AddSeconds(12));
        Assert.Empty(third);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }
}
