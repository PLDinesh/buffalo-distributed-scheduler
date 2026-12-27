namespace Scheduler.Shared.Execution;

public static class ExitCodeRuleEvaluator
{
    /// <summary>
    /// Evaluates whether an exit code matches a comma-separated rule of single integers or inclusive ranges (e.g. "0,2,5-7").
    /// Defaults to "0" when the rule is null or blank.
    /// </summary>
    public static bool IsSuccess(string? rule, int exitCode)
    {
        if (string.IsNullOrWhiteSpace(rule))
        {
            return exitCode == 0;
        }

        var segments = rule.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var segment in segments)
        {
            if (int.TryParse(segment, out var single))
            {
                if (exitCode == single)
                {
                    return true;
                }

                continue;
            }

            // Support ranges like "2-5" (handle negative numbers carefully by finding separator after index 0)
            var dashIdx = segment.IndexOf('-', startIndex: 1);
            if (dashIdx > 0 &&
                int.TryParse(segment[..dashIdx].Trim(), out var start) &&
                int.TryParse(segment[(dashIdx + 1)..].Trim(), out var end))
            {
                var lo = Math.Min(start, end);
                var hi = Math.Max(start, end);
                if (exitCode >= lo && exitCode <= hi)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
