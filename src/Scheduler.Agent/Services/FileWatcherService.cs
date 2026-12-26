using System.Text.RegularExpressions;
using Scheduler.Shared.Calendars;
using Scheduler.Shared.Variables;

namespace Scheduler.Agent.Services;

public sealed record FileWatchRule(
    Guid ScheduleId,
    string DirectoryPath,
    string FilenameRegex,
    string? CalendarCode = null,
    int QuietPeriodSeconds = 5);

public sealed record MatchedFileEvent(
    Guid ScheduleId,
    string FullPath,
    string FileName,
    long SizeBytes,
    DateTime DetectedAtUtc);

public sealed partial class FileWatcherService(CalendarRegistry? calendars = null)
{
    private readonly CalendarRegistry _calendars = calendars ?? new CalendarRegistry();
    private readonly Dictionary<string, (long Length, DateTime LastWriteUtc, DateTime FirstStableUtc)> _observations = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _emitted = new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<MatchedFileEvent>> PollOnceAsync(
        IEnumerable<FileWatchRule> rules,
        DateOnly referenceDate,
        DateTime? utcNowOverride = null,
        CancellationToken ct = default)
    {
        var now = utcNowOverride ?? DateTime.UtcNow;
        var matched = new List<MatchedFileEvent>();

        foreach (var rule in rules)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(rule.DirectoryPath))
            {
                continue;
            }

            var expandedPattern = ExpandDateTokens(rule.FilenameRegex, referenceDate, rule.CalendarCode);
            var regex = new Regex(expandedPattern, RegexOptions.IgnoreCase);

            foreach (var fullPath in Directory.EnumerateFiles(rule.DirectoryPath))
            {
                var fileName = Path.GetFileName(fullPath);
                if (!regex.IsMatch(fileName))
                {
                    continue;
                }

                var key = $"{rule.ScheduleId:N}|{fullPath}";
                if (_emitted.Contains(key))
                {
                    continue;
                }

                var info = new FileInfo(fullPath);
                if (!info.Exists)
                {
                    continue;
                }

                if (_observations.TryGetValue(key, out var obs) &&
                    obs.Length == info.Length &&
                    obs.LastWriteUtc == info.LastWriteTimeUtc)
                {
                    if ((now - obs.FirstStableUtc).TotalSeconds >= Math.Max(0, rule.QuietPeriodSeconds))
                    {
                        _emitted.Add(key);
                        matched.Add(new MatchedFileEvent(rule.ScheduleId, fullPath, fileName, info.Length, now));
                    }
                }
                else
                {
                    _observations[key] = (info.Length, info.LastWriteTimeUtc, now);
                    if (rule.QuietPeriodSeconds <= 0)
                    {
                        _emitted.Add(key);
                        matched.Add(new MatchedFileEvent(rule.ScheduleId, fullPath, fileName, info.Length, now));
                    }
                }
            }
        }

        return Task.FromResult<IReadOnlyList<MatchedFileEvent>>(matched);
    }

    public string ExpandDateTokens(string pattern, DateOnly referenceDate, string? calendarCode = null)
    {
        var evaluator = new FormulaEvaluator(_calendars);
        return TokenRegex().Replace(pattern, match =>
        {
            var token = match.Groups[1].Value;
            var fmt = match.Groups[2].Success ? match.Groups[2].Value : "yyyyMMdd";

            var expr = !string.IsNullOrWhiteSpace(calendarCode) &&
                       token.StartsWith("biz_", StringComparison.OrdinalIgnoreCase) &&
                       !token.Contains('(')
                ? $"{token}('{calendarCode}')"
                : token;

            try
            {
                return evaluator.Evaluate(expr, referenceDate).Format(fmt);
            }
            catch
            {
                return match.Value;
            }
        });
    }

    [GeneratedRegex(@"\{([A-Za-z0-9_+\-()']+)(?::([^}]+))?\}")]
    private static partial Regex TokenRegex();
}
