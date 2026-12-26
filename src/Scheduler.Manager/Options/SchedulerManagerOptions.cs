namespace Scheduler.Manager.Options;

public sealed class SchedulerManagerOptions
{
    public const string SectionName = "Scheduler";

    public bool CoLocatedMode { get; set; }
    public SeedOptions Seed { get; set; } = new();
    public NatsOptions Nats { get; set; } = new();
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
