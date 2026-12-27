namespace Scheduler.Agent.Options;

public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    public Guid AgentId { get; set; }
    public string Name { get; set; } = Environment.MachineName;
    public string ManagerBaseUrl { get; set; } = "http://localhost:5000";
    public string NatsUrl { get; set; } = "nats://localhost:4222";
    public string DataDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "agent-data");
    public string WorkspacesDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "workspaces");
    public bool IsCoLocated { get; set; }
    public List<string> Queues { get; set; } = ["default"];
    public int HeartbeatIntervalSeconds { get; set; } = 30;
    public int OutboxReplayIntervalSeconds { get; set; } = 5;
    public int MaxConcurrentSteps { get; set; } = 4;
}
