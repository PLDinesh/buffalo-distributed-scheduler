using System.Globalization;

namespace Scheduler.Shared.Logging;

public sealed class OpenObserveOptions
{
    public bool Enabled { get; init; } = true;
    public string Endpoint { get; init; } = "http://localhost:5080";
    public string Organization { get; init; } = "default";
    public string Stream { get; init; } = "scheduler-logs";
    public string Username { get; init; } = "root@scheduler.local";
    public string Password { get; init; } = "OpenObserve@123!";
    public string ServiceName { get; init; } = "Scheduler";
    public int BatchSize { get; init; } = 100;
    public int FlushIntervalSeconds { get; init; } = 2;

    public static OpenObserveOptions FromEnvironment(string serviceName)
    {
        var enabledRaw = Environment.GetEnvironmentVariable("OPENOBSERVE_ENABLED");
        var enabled = string.IsNullOrWhiteSpace(enabledRaw) || !string.Equals(enabledRaw, "false", StringComparison.OrdinalIgnoreCase);

        return new OpenObserveOptions
        {
            Enabled = enabled,
            Endpoint = GetEnv("OPENOBSERVE_URL", "http://localhost:5080").TrimEnd('/'),
            Organization = GetEnv("OPENOBSERVE_ORG", "default"),
            Stream = GetEnv("OPENOBSERVE_STREAM", "scheduler-logs"),
            Username = GetEnv("OPENOBSERVE_USER", "root@scheduler.local"),
            Password = GetEnv("OPENOBSERVE_PASSWORD", "OpenObserve@123!"),
            ServiceName = serviceName
        };
    }

    private static string GetEnv(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }
}

public sealed class LogRetentionOptions
{
    public int MaxDays { get; init; } = 7;
    public double MaxSizeGb { get; init; } = 10.0;
    public long MaxTotalBytes => (long)(Math.Max(0.01, MaxSizeGb) * 1024 * 1024 * 1024);

    public static LogRetentionOptions FromEnvironment()
    {
        var daysRaw = Environment.GetEnvironmentVariable("LOG_RETENTION_DAYS");
        var maxDays = int.TryParse(daysRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d > 0
            ? d
            : 7;

        var sizeRaw = Environment.GetEnvironmentVariable("LOG_MAX_SIZE_GB");
        var maxSizeGb = double.TryParse(sizeRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var gb) && gb > 0
            ? gb
            : 10.0;

        return new LogRetentionOptions
        {
            MaxDays = maxDays,
            MaxSizeGb = maxSizeGb
        };
    }
}
