using Cronos;
using Scheduler.Shared.Calendars;

namespace Scheduler.Manager.Scheduling;

public sealed record BusinessCalendarScheduleConfig(
    string Mode, // "nth_business_day" | "last_business_day" | "offset"
    int N = 1,
    int Offset = 0,
    string TimeOfDay = "09:00",
    string TimeZoneId = "UTC",
    IReadOnlyList<string>? CalendarCodes = null);

public static class ScheduleEvaluator
{
    public static DateTime? GetNextCronUtc(string cronExpression, string timeZoneId, DateTime utcNow)
    {
        var expr = CronExpression.Parse(cronExpression, CronFormat.Standard);
        var tz = ResolveTimeZone(timeZoneId);
        return expr.GetNextOccurrence(utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime(), tz);
    }

    public static DateTime? GetNextBusinessCalendarUtc(
        BusinessCalendarScheduleConfig config,
        CalendarRegistry registry,
        DateTime utcNow)
    {
        var tz = ResolveTimeZone(config.TimeZoneId);
        var time = TimeOnly.TryParse(config.TimeOfDay, out var parsed) ? parsed : new TimeOnly(9, 0);
        var utcBase = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(utcBase, tz);

        var calendarCodes = config.CalendarCodes is { Count: > 0 }
            ? config.CalendarCodes
            : [registry.DefaultCalendarCode ?? "WEEKDAYS"];

        var calendars = calendarCodes.Select(c => registry.Get(c)).ToList();

        DateTime? earliestUtc = null;
        for (var monthOffset = 0; monthOffset <= 12; monthOffset++)
        {
            var probe = new DateOnly(localNow.Year, localNow.Month, 1).AddMonths(monthOffset);

            foreach (var cal in calendars)
            {
                DateOnly targetDate;
                switch (config.Mode.ToLowerInvariant())
                {
                    case "last_business_day":
                        targetDate = cal.GetLastBusinessDayOfMonth(probe.Year, probe.Month);
                        break;
                    case "offset":
                    {
                        var anchor = config.N > 0
                            ? cal.GetNthBusinessDayOfMonth(probe.Year, probe.Month, config.N)
                            : cal.GetLastBusinessDayOfMonth(probe.Year, probe.Month);
                        targetDate = cal.AddBusinessDays(anchor, config.Offset);
                        break;
                    }
                    default: // nth_business_day
                        targetDate = cal.GetNthBusinessDayOfMonth(probe.Year, probe.Month, Math.Max(1, config.N));
                        break;
                }

                var candidateLocal = targetDate.ToDateTime(time, DateTimeKind.Unspecified);
                var candidateUtc = TimeZoneInfo.ConvertTimeToUtc(candidateLocal, tz);

                if (candidateUtc > utcBase && (earliestUtc is null || candidateUtc < earliestUtc))
                {
                    earliestUtc = candidateUtc;
                }
            }

            if (earliestUtc is not null)
            {
                return earliestUtc;
            }
        }

        return null;
    }

    public static TimeZoneInfo ResolveTimeZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId) || string.Equals(timeZoneId, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch
        {
            return TimeZoneInfo.Utc;
        }
    }
}
