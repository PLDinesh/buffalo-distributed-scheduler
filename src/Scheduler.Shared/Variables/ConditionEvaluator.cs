namespace Scheduler.Shared.Variables;

public static class ConditionEvaluator
{
    /// <summary>
    /// Evaluates a simple precondition expression against workflow variables.
    /// Supports operators: ==, !=, &gt;=, &lt;=, &gt;, &lt;, contains.
    /// Blank or null expressions evaluate to true.
    /// </summary>
    public static bool Evaluate(string? expression, IReadOnlyDictionary<string, string> variables)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return true;
        }

        var trimmed = expression.Trim();
        var operators = new[] { "==", "!=", ">=", "<=", ">", "<", " contains " };

        foreach (var op in operators)
        {
            var idx = trimmed.IndexOf(op, StringComparison.OrdinalIgnoreCase);
            if (idx <= 0)
            {
                continue;
            }

            var leftKey = trimmed[..idx].Trim().TrimStart('$').Trim('{', '}');
            var rightRaw = trimmed[(idx + op.Length)..].Trim().Trim('"', '\'');
            var leftVal = variables.TryGetValue(leftKey, out var v) ? v : leftKey;
            var rightVal = variables.TryGetValue(rightRaw, out var rv) ? rv : rightRaw;

            return op.Trim().ToLowerInvariant() switch
            {
                "==" => string.Equals(leftVal, rightVal, StringComparison.OrdinalIgnoreCase),
                "!=" => !string.Equals(leftVal, rightVal, StringComparison.OrdinalIgnoreCase),
                "contains" => leftVal.Contains(rightVal, StringComparison.OrdinalIgnoreCase),
                ">" => CompareValues(leftVal, rightVal) > 0,
                "<" => CompareValues(leftVal, rightVal) < 0,
                ">=" => CompareValues(leftVal, rightVal) >= 0,
                "<=" => CompareValues(leftVal, rightVal) <= 0,
                _ => false
            };
        }

        // Fallback: single variable truthiness check
        var key = trimmed.TrimStart('$').Trim('{', '}');
        if (variables.TryGetValue(key, out var val))
        {
            return !string.IsNullOrWhiteSpace(val) &&
                   !string.Equals(val, "false", StringComparison.OrdinalIgnoreCase) &&
                   val != "0";
        }

        return false;
    }

    private static int CompareValues(string left, string right)
    {
        if (double.TryParse(left, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lNum) &&
            double.TryParse(right, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rNum))
        {
            return lNum.CompareTo(rNum);
        }

        return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }
}
