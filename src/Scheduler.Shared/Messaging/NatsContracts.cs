using Scheduler.Shared.Models;

namespace Scheduler.Shared.Messaging;

public static class NatsSubjects
{
    public static string StepDispatchByAgent(Guid agentId) => $"scheduler.steps.agent.{agentId:N}";
    public static string StepDispatchByQueue(string queue) => $"scheduler.steps.queue.{queue}";
    public static string StepCancelByAgent(Guid agentId) => $"scheduler.steps.cancel.{agentId:N}";
    public const string StepDispatchCoLocated = "scheduler.steps.colocated";
    public const string StepStatusReceipt = "scheduler.receipts.step";
    public const string AgentHeartbeat = "scheduler.agents.heartbeat";
    public static string ProvisionRequest(Guid agentId) => $"scheduler.provision.agent.{agentId:N}";
}

public sealed record StepCancelMessage(
    Guid RunId,
    Guid StepRunId,
    string Reason);

public sealed record StepDispatchMessage(
    Guid RunId,
    Guid StepRunId,
    Guid StepId,
    string StepKey,
    string StepType,
    int Attempt,
    int TimeoutSeconds,
    string InputsJson,
    Dictionary<string, string> Variables,
    IReadOnlyList<string>? SecretsToRedact = null,
    string? TargetAgentId = null,
    string? TargetQueue = null,
    bool IsCoLocated = false,
    string? SuccessExitCodes = null,
    string? LogMatchPattern = null,
    bool LogMatchIndicatesFailure = false,
    int Priority = 50);

public sealed record StepReceiptMessage(
    string IdempotencyKey,
    Guid RunId,
    Guid StepRunId,
    string StepKey,
    Guid AgentId,
    int Attempt,
    StepRunStatus Status,
    int? ExitCode,
    string? ErrorMessage,
    Dictionary<string, string>? Outputs,
    DateTime StartedAtUtc,
    DateTime CompletedAtUtc,
    int LogChunkCount = 0);

public sealed record AgentCapabilities(
    string OsPlatform,
    string Architecture,
    IReadOnlyList<string> DotNetSdks,
    string? PythonVersion,
    string? NodeVersion,
    string? PowerShellVersion,
    string? BashVersion);

public sealed record AgentRegistrationRequest(
    Guid AgentId,
    string Name,
    string HostName,
    bool IsCoLocated,
    IReadOnlyList<string> Queues,
    AgentCapabilities Capabilities);

public sealed record AgentHeartbeatMessage(
    Guid AgentId,
    string Status,
    DateTime TimestampUtc,
    int ActiveSteps);

public sealed record ProvisioningRequest(
    string Runtime, // "python" | "nodejs" | "csharp"
    string WorkspaceName,
    string? Version,
    Dictionary<string, string> Files,
    IReadOnlyList<string>? NuGetPackages = null);

public sealed record ProvisioningResult(
    bool Success,
    string Runtime,
    string WorkspacePath,
    string StdOut,
    string StdErr,
    IReadOnlyList<string> Diagnostics,
    string? ErrorMessage = null);
