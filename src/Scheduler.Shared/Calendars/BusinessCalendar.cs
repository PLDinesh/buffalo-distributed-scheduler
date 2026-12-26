namespace Scheduler.Shared.Calendars;

public interface IBusinessCalendar
{
    string Code { get; }
    string Name { get; }
    IReadOnlySet<DateOnly> Holidays { get; }

    bool IsBusinessDay(DateOnly date);
    DateOnly GetBusinessToday(DateOnly refDate);
    DateOnly GetPreviousBusinessDay(DateOnly refDate);
    DateOnly AddBusinessDays(DateOnly refDate, int offset);
    DateOnly GetPreviousBusinessMonthStart(DateOnly refDate);
    DateOnly GetPreviousBusinessMonthEnd(DateOnly refDate);
    DateOnly GetPreviousBusinessQuarterStart(DateOnly refDate);
    DateOnly GetPreviousBusinessQuarterEnd(DateOnly refDate);
    DateOnly GetPreviousBusinessYearStart(DateOnly refDate);
    DateOnly GetPreviousBusinessYearEnd(DateOnly refDate);
    DateOnly GetNthBusinessDayOfMonth(int year, int month, int n);
    DateOnly GetLastBusinessDayOfMonth(int year, int month);
}

public sealed class BusinessCalendar : IBusinessCalendar
{
    private readonly HashSet<DateOnly> _holidays;

    public BusinessCalendar(string code, string name, IEnumerable<DateOnly>? holidays = null)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("Calendar code cannot be empty.", nameof(code));
        }

        Code = code;
        Name = string.IsNullOrWhiteSpace(name) ? code : name;
        _holidays = holidays is null ? [] : new HashSet<DateOnly>(holidays);
    }

    public string Code { get; }
    public string Name { get; }
    public IReadOnlySet<DateOnly> Holidays => _holidays;

    public bool IsBusinessDay(DateOnly date) =>
        date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !_holidays.Contains(date);

    public DateOnly GetBusinessToday(DateOnly refDate)
    {
        var current = refDate;
        while (!IsBusinessDay(current))
        {
            current = current.AddDays(-1);
        }

        return current;
    }

    public DateOnly GetPreviousBusinessDay(DateOnly refDate) => AddBusinessDays(refDate, -1);

    public DateOnly AddBusinessDays(DateOnly refDate, int offset)
    {
        if (offset == 0)
        {
            return GetBusinessToday(refDate);
        }

        var step = offset > 0 ? 1 : -1;
        var remaining = Math.Abs(offset);
        var current = refDate;

        while (remaining > 0)
        {
            current = current.AddDays(step);
            if (IsBusinessDay(current))
            {
                remaining--;
            }
        }

        return current;
    }

    public DateOnly GetPreviousBusinessMonthStart(DateOnly refDate)
    {
        var start = CalendarDateMath.PrevMonthStart(refDate);
        return FirstBusinessDayOnOrAfter(start);
    }

    public DateOnly GetPreviousBusinessMonthEnd(DateOnly refDate)
    {
        var end = CalendarDateMath.PrevMonthEnd(refDate);
        return LastBusinessDayOnOrBefore(end);
    }

    public DateOnly GetPreviousBusinessQuarterStart(DateOnly refDate)
    {
        var start = CalendarDateMath.PrevQuarterStart(refDate);
        return FirstBusinessDayOnOrAfter(start);
    }

    public DateOnly GetPreviousBusinessQuarterEnd(DateOnly refDate)
    {
        var end = CalendarDateMath.PrevQuarterEnd(refDate);
        return LastBusinessDayOnOrBefore(end);
    }

    public DateOnly GetPreviousBusinessYearStart(DateOnly refDate)
    {
        var start = CalendarDateMath.PrevYearStart(refDate);
        return FirstBusinessDayOnOrAfter(start);
    }

    public DateOnly GetPreviousBusinessYearEnd(DateOnly refDate)
    {
        var end = CalendarDateMath.PrevYearEnd(refDate);
        return LastBusinessDayOnOrBefore(end);
    }

    public DateOnly GetNthBusinessDayOfMonth(int year, int month, int n)
    {
        if (n <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(n), "Business day index must be >= 1.");
        }

        var current = new DateOnly(year, month, 1);
        var count = 0;

        while (current.Month == month)
        {
            if (IsBusinessDay(current))
            {
                count++;
                if (count == n)
                {
                    return current;
                }
            }

            current = current.AddDays(1);
        }

        throw new InvalidOperationException($"Month {year:D4}-{month:D2} has fewer than {n} business days in calendar '{Code}'.");
    }

    public DateOnly GetLastBusinessDayOfMonth(int year, int month)
    {
        var end = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        return LastBusinessDayOnOrBefore(end);
    }

    private DateOnly FirstBusinessDayOnOrAfter(DateOnly date)
    {
        var current = date;
        while (!IsBusinessDay(current))
        {
            current = current.AddDays(1);
        }

        return current;
    }

    private DateOnly LastBusinessDayOnOrBefore(DateOnly date)
    {
        var current = date;
        while (!IsBusinessDay(current))
        {
            current = current.AddDays(-1);
        }

        return current;
    }
}

public static class CalendarDateMath
{
    public static DateOnly Today(DateOnly refDate) => refDate;

    public static DateOnly Yesterday(DateOnly refDate) => refDate.AddDays(-1);

    public static DateOnly AddDays(DateOnly refDate, int offset) => refDate.AddDays(offset);

    public static DateOnly PrevMonthStart(DateOnly refDate)
    {
        var prevMonth = refDate.AddMonths(-1);
        return new DateOnly(prevMonth.Year, prevMonth.Month, 1);
    }

    public static DateOnly PrevMonthEnd(DateOnly refDate)
    {
        var firstOfCurrent = new DateOnly(refDate.Year, refDate.Month, 1);
        return firstOfCurrent.AddDays(-1);
    }

    public static DateOnly PrevQuarterStart(DateOnly refDate)
    {
        var currentQuarter = (refDate.Month - 1) / 3; // 0..3
        var prevQuarterYear = currentQuarter == 0 ? refDate.Year - 1 : refDate.Year;
        var prevQuarterStartMonth = currentQuarter == 0 ? 10 : ((currentQuarter - 1) * 3) + 1;
        return new DateOnly(prevQuarterYear, prevQuarterStartMonth, 1);
    }

    public static DateOnly PrevQuarterEnd(DateOnly refDate)
    {
        var currentQuarter = (refDate.Month - 1) / 3;
        var currentQuarterStart = new DateOnly(refDate.Year, (currentQuarter * 3) + 1, 1);
        return currentQuarterStart.AddDays(-1);
    }

    public static DateOnly PrevYearStart(DateOnly refDate) => new(refDate.Year - 1, 1, 1);

    public static DateOnly PrevYearEnd(DateOnly refDate) => new(refDate.Year - 1, 12, 31);
}

public sealed class CalendarRegistry
{
    private readonly Dictionary<string, IBusinessCalendar> _calendars = new(StringComparer.OrdinalIgnoreCase);

    public CalendarRegistry(IEnumerable<IBusinessCalendar>? calendars = null, string? defaultCalendarCode = null)
    {
        if (calendars is not null)
        {
            foreach (var calendar in calendars)
            {
                Register(calendar);
            }
        }

        if (!string.IsNullOrWhiteSpace(defaultCalendarCode))
        {
            DefaultCalendarCode = defaultCalendarCode;
        }
        else if (_calendars.Count > 0)
        {
            DefaultCalendarCode = _calendars.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).First();
        }
    }

    public string? DefaultCalendarCode { get; set; }

    public void Register(IBusinessCalendar calendar)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        _calendars[calendar.Code] = calendar;
        DefaultCalendarCode ??= calendar.Code;
    }

    public IBusinessCalendar Get(string? code = null)
    {
        var resolvedCode = string.IsNullOrWhiteSpace(code) ? DefaultCalendarCode : code;
        if (string.IsNullOrWhiteSpace(resolvedCode))
        {
            return new BusinessCalendar("WEEKDAYS", "Standard Weekdays (No Holidays)");
        }

        if (_calendars.TryGetValue(resolvedCode, out var calendar))
        {
            return calendar;
        }

        throw new KeyNotFoundException($"Calendar '{resolvedCode}' is not registered.");
    }

    public bool TryGet(string code, out IBusinessCalendar? calendar) => _calendars.TryGetValue(code, out calendar);

    public IReadOnlyCollection<IBusinessCalendar> All => _calendars.Values;
}
