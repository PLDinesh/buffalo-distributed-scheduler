using System.Text.RegularExpressions;

namespace Scheduler.Shared.Security;

public static partial class SecretRedactor
{
    public const string Replacement = "[REDACTED]";

    public static string Redact(string input, IEnumerable<string>? secretValues = null)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var result = input;

        if (secretValues is not null)
        {
            foreach (var secret in secretValues
                         .Where(s => !string.IsNullOrEmpty(s))
                         .OrderByDescending(s => s.Length))
            {
                result = result.Replace(secret, Replacement, StringComparison.Ordinal);
            }
        }

        result = PasswordKvRegex().Replace(result, $"$1={Replacement}");
        result = BearerRegex().Replace(result, $"Bearer {Replacement}");
        return result;
    }

    [GeneratedRegex(@"(?i)\b(password|pwd|secret|api[_-]?key|token)\s*=\s*[^;\s&""']+")]
    private static partial Regex PasswordKvRegex();

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9\-._~+/]+=*")]
    private static partial Regex BearerRegex();
}
