using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Scheduler.Agent.Options;
using Scheduler.Agent.Storage;
using Scheduler.Executors.Core;
using Scheduler.Shared.Logging;
using Scheduler.Shared.Messaging;
using Scheduler.Shared.Models;
using Scheduler.Shared.Security;

namespace Scheduler.Agent.Services;

public sealed class StepExecutionCoordinator(
    AgentLocalStore store,
    StepExecutorRegistry executorRegistry,
    OutboxReplayService replayService,
    IOptions<AgentOptions> options,
    ILogger<StepExecutionCoordinator> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<StepReceiptMessage> ExecuteAsync(StepDispatchMessage dispatch, CancellationToken ct = default)
    {
        var startedAt = DateTime.UtcNow;
        var agentId = options.Value.AgentId == Guid.Empty ? Guid.NewGuid() : options.Value.AgentId;
        var workspaceDir = Path.Combine(options.Value.WorkspacesDirectory, dispatch.RunId.ToString("N"), dispatch.StepRunId.ToString("N"));
        Directory.CreateDirectory(workspaceDir);

        await store.SaveAssignmentAsync(
            dispatch.RunId,
            dispatch.StepRunId,
            dispatch.StepKey,
            nameof(StepRunStatus.Running),
            JsonSerializer.Serialize(dispatch, JsonOptions),
            ct);

        using var logScope = logger.BeginScope(new Dictionary<string, object>
        {
            ["RunId"] = dispatch.RunId,
            ["StepRunId"] = dispatch.StepRunId,
            ["AgentId"] = agentId
        });

        StepExecutionResult result;
        try
        {
            var executor = executorRegistry.Get(dispatch.StepType);
            var ctx = new StepExecutionContext(
                dispatch.RunId,
                dispatch.StepRunId,
                dispatch.StepKey,
                dispatch.StepType,
                dispatch.InputsJson,
                dispatch.Variables,
                workspaceDir,
                Math.Max(1, dispatch.TimeoutSeconds),
                dispatch.SecretsToRedact ?? []);

            result = await executor.ExecuteAsync(ctx, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception while executing step {StepKey} ({StepType}).", dispatch.StepKey, dispatch.StepType);
            result = StepExecutionResult.Fail(ex.Message, exitCode: -1, logOutput: ex.ToString());
        }

        var completedAt = DateTime.UtcNow;
        var redactedLog = SecretRedactor.Redact(result.LogOutput, dispatch.SecretsToRedact);
        var chunks = LogChunker.CompressAndChunk(Encoding.UTF8.GetBytes(redactedLog));
        await store.SavePendingLogChunksAsync(dispatch.RunId, dispatch.StepRunId, chunks, ct);

        var status = result.Success ? StepRunStatus.Succeeded : StepRunStatus.Failed;
        var receipt = new StepReceiptMessage(
            IdempotencyKey: $"{dispatch.StepRunId:N}:{dispatch.Attempt}:terminal",
            RunId: dispatch.RunId,
            StepRunId: dispatch.StepRunId,
            StepKey: dispatch.StepKey,
            AgentId: agentId,
            Attempt: dispatch.Attempt,
            Status: status,
            ExitCode: result.ExitCode,
            ErrorMessage: result.ErrorMessage is null ? null : SecretRedactor.Redact(result.ErrorMessage, dispatch.SecretsToRedact),
            Outputs: result.Outputs,
            StartedAtUtc: startedAt,
            CompletedAtUtc: completedAt,
            LogChunkCount: chunks.Count);

        await store.UpdateAssignmentStatusAsync(dispatch.StepRunId, status.ToString(), ct);
        await store.EnqueueReceiptAsync(receipt.IdempotencyKey, receipt.StepRunId, JsonSerializer.Serialize(receipt, JsonOptions), ct);

        // Best-effort immediate delivery; if Manager is offline, background OutboxReplayService retries in order
        await replayService.ReplayPendingAsync(ct);

        return receipt;
    }
}
