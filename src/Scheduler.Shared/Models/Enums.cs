namespace Scheduler.Shared.Models;

public enum StepFailureAction
{
    Abort,
    ContinueOnError,
    BranchOnFail
}

public enum DependencyCondition
{
    OnSuccess,
    OnCompleted,
    OnFailed
}

public enum JoinCondition
{
    AllSucceeded,
    AllCompleted,
    AnySucceeded
}

public enum StepRunStatus
{
    Pending,
    Queued,
    WaitingResource,
    WaitingRetry,
    Running,
    Succeeded,
    Failed,
    Skipped,
    Cancelled
}

public enum AlertEventType
{
    RunFailed,
    RunSucceeded,
    StepFailed,
    SlaWarning,
    SlaBreached,
    AgentOffline
}

public enum AlertChannelType
{
    InApp,
    Webhook,
    Email
}

public enum AlertStatus
{
    New,
    Acknowledged,
    Resolved
}

public enum VariableType
{
    Date,
    DateTime,
    String,
    Integer
}

public enum OverlapPolicy
{
    Allow,
    Skip,
    QueueOne,
    CancelPrevious
}

public enum TriggerType
{
    Cron,
    BusinessCalendar,
    FileWatcher,
    NatsQueue
}

public static class StepRunStatusExtensions
{
    public static bool IsTerminal(this StepRunStatus status) =>
        status is StepRunStatus.Succeeded or StepRunStatus.Failed or StepRunStatus.Skipped or StepRunStatus.Cancelled;
}
