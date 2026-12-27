namespace Scheduler.Manager.Data.Entities;

public sealed class User
{
    public Guid Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string AuthProvider { get; set; } = "Local";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    public ICollection<UserRole> UserRoles { get; set; } = [];
}

public sealed class Role
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string PermissionsJson { get; set; } = "[]";

    public ICollection<UserRole> UserRoles { get; set; } = [];
}

public sealed class UserRole
{
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;

    public Guid RoleId { get; set; }
    public Role Role { get; set; } = null!;
}

public sealed class Agent
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string OsPlatform { get; set; } = string.Empty;
    public string Architecture { get; set; } = string.Empty;
    public bool IsCoLocated { get; set; }
    public string Status { get; set; } = "Offline";
    public int MaxConcurrentSteps { get; set; } = 4;
    public int ActiveSteps { get; set; }
    public string CapabilitiesJson { get; set; } = "{}";
    public string QueuesJson { get; set; } = "[]";
    public DateTime? LastHeartbeatUtc { get; set; }
    public DateTime RegisteredAtUtc { get; set; }
}

public sealed class Calendar
{
    public Guid Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string TimeZoneId { get; set; } = "UTC";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }

    public ICollection<CalendarHoliday> Holidays { get; set; } = [];
}

public sealed class CalendarHoliday
{
    public Guid Id { get; set; }
    public Guid CalendarId { get; set; }
    public Calendar Calendar { get; set; } = null!;
    public DateOnly HolidayDate { get; set; }
    public string Name { get; set; } = string.Empty;
}

public sealed class Workflow
{
    public Guid Id { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public bool IsActive { get; set; } = true;
    public bool IsHeld { get; set; }
    public string? SlaDeadlineTime { get; set; }
    public string SlaTimeZoneId { get; set; } = "UTC";
    public int? SlaMaxDurationMinutes { get; set; }
    public int SlaWarningPercent { get; set; } = 80;
    public string FolderPath { get; set; } = "/";
    public string TagsJson { get; set; } = "[]";
    public bool IsArchived { get; set; }
    public DateTime? DeletedAtUtc { get; set; }
    public string VariablesJson { get; set; } = "[]";
    public string CreatedBy { get; set; } = "system";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    public ICollection<WorkflowStep> Steps { get; set; } = [];
    public ICollection<StepDependency> Dependencies { get; set; } = [];
    public ICollection<WorkflowSchedule> Schedules { get; set; } = [];
}

public sealed class WorkflowStep
{
    public Guid Id { get; set; }
    public Guid WorkflowId { get; set; }
    public Workflow Workflow { get; set; } = null!;
    public string StepKey { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string StepType { get; set; } = "echo";
    public string TargetSelectorJson { get; set; } = "{}";
    public string InputsJson { get; set; } = "{}";
    public string OutputsJson { get; set; } = "{}";
    public string RetryPolicyJson { get; set; } = "{}";
    public int TimeoutSeconds { get; set; } = 300;
    public string OnFailure { get; set; } = "abort";
    public string JoinCondition { get; set; } = "all_succeeded";
    public bool IsSoftDisabled { get; set; }
    public int Priority { get; set; } = 50;
    public string RequiredResourcesJson { get; set; } = "{}";
    public string? SuccessExitCodes { get; set; }
    public string? LogMatchPattern { get; set; }
    public bool LogMatchIndicatesFailure { get; set; }
    public string? PreconditionExpression { get; set; }
    public double PositionX { get; set; }
    public double PositionY { get; set; }
}

public sealed class StepDependency
{
    public Guid Id { get; set; }
    public Guid WorkflowId { get; set; }
    public Workflow Workflow { get; set; } = null!;
    public Guid StepId { get; set; }
    public WorkflowStep Step { get; set; } = null!;
    public Guid DependsOnStepId { get; set; }
    public WorkflowStep DependsOnStep { get; set; } = null!;
    public string Condition { get; set; } = "on_success";
}

public sealed class WorkflowSchedule
{
    public Guid Id { get; set; }
    public Guid WorkflowId { get; set; }
    public Workflow Workflow { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public string TriggerType { get; set; } = "Cron";
    public string ConfigJson { get; set; } = "{}";
    public string OverlapPolicy { get; set; } = "skip";
    public bool IsEnabled { get; set; } = true;
    public bool RunLastMissed { get; set; }
    public DateTime? NextRunUtc { get; set; }
    public DateTime? LastRunUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class WorkflowRun
{
    public Guid Id { get; set; }
    public Guid WorkflowId { get; set; }
    public int WorkflowVersion { get; set; }
    public string TriggerType { get; set; } = "Manual";
    public string TriggeredBy { get; set; } = "system";
    public string Status { get; set; } = "Queued";
    public string VariablesSnapshotJson { get; set; } = "{}";
    public DateTime? SlaDeadlineUtc { get; set; }
    public string SlaStatus { get; set; } = "None";
    public Guid? ParentRunId { get; set; }
    public Guid? ParentStepRunId { get; set; }
    public int NestingDepth { get; set; }
    public DateTime QueuedAtUtc { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public string? ErrorMessage { get; set; }

    public ICollection<StepRun> StepRuns { get; set; } = [];
}

public sealed class StepRun
{
    public Guid Id { get; set; }
    public Guid WorkflowRunId { get; set; }
    public WorkflowRun WorkflowRun { get; set; } = null!;
    public Guid StepId { get; set; }
    public string StepKey { get; set; } = string.Empty;
    public Guid? AgentId { get; set; }
    public int Attempt { get; set; } = 1;
    public int Priority { get; set; } = 50;
    public string? AssignedQueue { get; set; }
    public string Status { get; set; } = "Pending";
    public string InputsSnapshotJson { get; set; } = "{}";
    public string OutputsJson { get; set; } = "{}";
    public int? ExitCode { get; set; }
    public DateTime? NextRetryAtUtc { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public string? ErrorMessage { get; set; }
    public int LogChunkCount { get; set; }
    public bool LogComplete { get; set; }
}

public sealed class StepLogChunk
{
    public Guid Id { get; set; }
    public Guid WorkflowRunId { get; set; }
    public Guid StepRunId { get; set; }
    public int ChunkIndex { get; set; }
    public int TotalChunks { get; set; }
    public string Sha256Checksum { get; set; } = string.Empty;
    public bool IsFinal { get; set; }
    public int ByteLength { get; set; }
    public byte[] CompressedData { get; set; } = [];
    public DateTime UploadedAtUtc { get; set; }
}

public sealed class Connection
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ConnectionType { get; set; } = string.Empty;
    public string EncryptedConfig { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class SecretEntry
{
    public Guid Id { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string EncryptedValue { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class PgpKey
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public string KeyType { get; set; } = "Public";
    public string EncryptedKeyMaterial { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class RuleSet
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string RulesJson { get; set; } = "[]";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class AuditLog
{
    public Guid Id { get; set; }
    public DateTime TimestampUtc { get; set; }
    public string Actor { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public string EntityId { get; set; } = string.Empty;
    public string DetailsJson { get; set; } = "{}";
    public string TraceId { get; set; } = string.Empty;
}

public sealed class ProcessedReceipt
{
    public Guid Id { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public Guid StepRunId { get; set; }
    public DateTime ProcessedAtUtc { get; set; }
}

public sealed class AgentEnvironment
{
    public Guid Id { get; set; }
    public Guid AgentId { get; set; }
    public string AgentName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Runtime { get; set; } = string.Empty;
    public string? Version { get; set; }
    public string WorkspacePath { get; set; } = string.Empty;
    public string Status { get; set; } = "Ready";
    public string DiagnosticsJson { get; set; } = "[]";
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class AlertRule
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public Guid? WorkflowId { get; set; }
    public string EventType { get; set; } = "RunFailed";
    public string ChannelType { get; set; } = "InApp";
    public string TargetConfigJson { get; set; } = "{}";
    public bool IsEnabled { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class AlertInstance
{
    public Guid Id { get; set; }
    public Guid? AlertRuleId { get; set; }
    public Guid? WorkflowId { get; set; }
    public Guid? WorkflowRunId { get; set; }
    public Guid? StepRunId { get; set; }
    public Guid? AgentId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string Severity { get; set; } = "Warning";
    public string Status { get; set; } = "New";
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? AcknowledgedBy { get; set; }
    public DateTime? AcknowledgedAtUtc { get; set; }
    public string? ResolvedBy { get; set; }
    public DateTime? ResolvedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class ExecutionQueue
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string State { get; set; } = "Active"; // Active | Paused | Closed
    public int MaxConcurrency { get; set; } = 10;
    public string DispatchStrategy { get; set; } = "RoundRobin"; // RoundRobin | LeastBusy
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class ResourceLock
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int TotalUnits { get; set; } = 1;
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class ResourceAllocation
{
    public Guid Id { get; set; }
    public Guid ResourceLockId { get; set; }
    public ResourceLock ResourceLock { get; set; } = null!;
    public Guid WorkflowRunId { get; set; }
    public Guid StepRunId { get; set; }
    public int Units { get; set; } = 1;
    public DateTime AllocatedAtUtc { get; set; }
}
