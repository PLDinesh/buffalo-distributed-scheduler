namespace Scheduler.Manager.Options;

public sealed class SchedulerManagerOptions
{
    public const string SectionName = "Scheduler";

    public bool CoLocatedMode { get; set; }
    public int HistoryRetentionDays { get; set; } = 30;
    public int AuditRetentionDays { get; set; } = 90;
    public SeedOptions Seed { get; set; } = new();
    public NatsOptions Nats { get; set; } = new();
    public SmtpOptions Smtp { get; set; } = new();
}

public sealed class SeedOptions
{
    public bool Enabled { get; set; } = true;
    public string AdminUsername { get; set; } = "admin";
    public string? AdminPassword { get; set; }
}

public sealed class NatsOptions
{
    public string Url { get; set; } = "nats://localhost:4222";
}

public sealed class SmtpOptions
{
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string FromAddress { get; set; } = "scheduler@localhost";
}
