using Scheduler.Shared.Calendars;
using Xunit;

namespace Scheduler.Shared.Tests;

public sealed class BusinessCalendarTests
{
    [Fact]
    public void IsBusinessDay_HandlesWeekendsAndHolidays()
    {
        var cal = new BusinessCalendar("US_BANK", "US Bank", [new DateOnly(2026, 10, 12)]);

        Assert.True(cal.IsBusinessDay(new DateOnly(2026, 10, 9)));   // Fri
        Assert.False(cal.IsBusinessDay(new DateOnly(2026, 10, 10))); // Sat
        Assert.False(cal.IsBusinessDay(new DateOnly(2026, 10, 11))); // Sun
        Assert.False(cal.IsBusinessDay(new DateOnly(2026, 10, 12))); // Mon holiday
        Assert.True(cal.IsBusinessDay(new DateOnly(2026, 10, 13)));  // Tue
    }

    [Fact]
    public void GetBusinessToday_WeekendAndHolidayCluster_RollsBack()
    {
        var holidays = new[]
        {
            new DateOnly(2026, 12, 24), // Thu
            new DateOnly(2026, 12, 25), // Fri
            new DateOnly(2026, 12, 28)  // Mon
        };
        var cal = new BusinessCalendar("CLUSTER", "Cluster", holidays);

        Assert.Equal(new DateOnly(2026, 12, 23), cal.GetBusinessToday(new DateOnly(2026, 12, 28)));
        Assert.Equal(new DateOnly(2026, 12, 29), cal.AddBusinessDays(new DateOnly(2026, 12, 23), 1));
    }

    [Fact]
    public void LeapYear_February29_HandledProperly()
    {
        var cal = new BusinessCalendar("WEEKDAYS", "Weekdays");

        // 2024-02-29 is Thursday (leap year)
        Assert.Equal(new DateOnly(2024, 2, 29), cal.GetLastBusinessDayOfMonth(2024, 2));
        Assert.Equal(new DateOnly(2024, 2, 29), CalendarDateMath.PrevMonthEnd(new DateOnly(2024, 3, 15)));

        // 2026-02-28 is Saturday -> last biz day is Friday 2026-02-27
        Assert.Equal(new DateOnly(2026, 2, 27), cal.GetLastBusinessDayOfMonth(2026, 2));
        Assert.Equal(new DateOnly(2026, 2, 28), CalendarDateMath.PrevMonthEnd(new DateOnly(2026, 3, 1)));
    }

    [Fact]
    public void QuarterAndYearBoundaries_CalculateAccurately()
    {
        var cal = new BusinessCalendar("US_GEN", "US General", [new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31)]);

        // Ref: Jan 1, 2026 -> Prev Year = 2025, Prev Quarter = Q4 2025
        var jan1 = new DateOnly(2026, 1, 1);
        Assert.Equal(new DateOnly(2025, 1, 1), CalendarDateMath.PrevYearStart(jan1));
        Assert.Equal(new DateOnly(2025, 12, 31), CalendarDateMath.PrevYearEnd(jan1));
        Assert.Equal(new DateOnly(2025, 1, 2), cal.GetPreviousBusinessYearStart(jan1));
        Assert.Equal(new DateOnly(2025, 12, 30), cal.GetPreviousBusinessYearEnd(jan1));

        Assert.Equal(new DateOnly(2025, 10, 1), CalendarDateMath.PrevQuarterStart(jan1));
        Assert.Equal(new DateOnly(2025, 12, 31), CalendarDateMath.PrevQuarterEnd(jan1));
        Assert.Equal(new DateOnly(2025, 12, 30), cal.GetPreviousBusinessQuarterEnd(jan1));

        // Ref: Apr 1 -> Q1, Jul 1 -> Q2, Oct 1 -> Q3
        Assert.Equal(new DateOnly(2026, 1, 1), CalendarDateMath.PrevQuarterStart(new DateOnly(2026, 4, 1)));
        Assert.Equal(new DateOnly(2026, 3, 31), CalendarDateMath.PrevQuarterEnd(new DateOnly(2026, 4, 1)));
        Assert.Equal(new DateOnly(2026, 4, 1), CalendarDateMath.PrevQuarterStart(new DateOnly(2026, 7, 1)));
        Assert.Equal(new DateOnly(2026, 6, 30), CalendarDateMath.PrevQuarterEnd(new DateOnly(2026, 7, 1)));
        Assert.Equal(new DateOnly(2026, 7, 1), CalendarDateMath.PrevQuarterStart(new DateOnly(2026, 10, 1)));
        Assert.Equal(new DateOnly(2026, 9, 30), CalendarDateMath.PrevQuarterEnd(new DateOnly(2026, 10, 1)));
    }

    [Fact]
    public void MultipleCalendars_ProduceDifferentBusinessDays()
    {
        var usGeneral = new BusinessCalendar("US_GENERAL", "US General");
        var usBank = new BusinessCalendar("US_BANK", "US Bank", [new DateOnly(2026, 10, 12)]);
        var registry = new CalendarRegistry([usGeneral, usBank], defaultCalendarCode: "US_GENERAL");

        var tuesday = new DateOnly(2026, 10, 13);
        Assert.Equal(new DateOnly(2026, 10, 12), registry.Get("US_GENERAL").GetPreviousBusinessDay(tuesday));
        Assert.Equal(new DateOnly(2026, 10, 9), registry.Get("US_BANK").GetPreviousBusinessDay(tuesday));
    }

    [Fact]
    public void GetNthBusinessDayOfMonth_Works()
    {
        var cal = new BusinessCalendar("US", "US", [new DateOnly(2026, 1, 1)]);
        // Jan 1 Thu (holiday), Jan 2 Fri (1st biz day), Jan 5 Mon (2nd biz day)
        Assert.Equal(new DateOnly(2026, 1, 2), cal.GetNthBusinessDayOfMonth(2026, 1, 1));
        Assert.Equal(new DateOnly(2026, 1, 5), cal.GetNthBusinessDayOfMonth(2026, 1, 2));
    }
}
