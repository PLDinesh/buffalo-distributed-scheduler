using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Scheduler.Agent.Options;
using Scheduler.Agent.Storage;
using Scheduler.Executors.Core;
using Scheduler.Shared.Execution;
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
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeSteps = new();
    private readonly SemaphoreSlim _concurrencyGate = new(Math.Max(1, options.Value.MaxConcurrentSteps));

    public int ActiveStepCount => _activeSteps.Count;

    public bool TryCancelStep(Guid stepRunId)
    {
        if (_activeSteps.TryGetValue(stepRunId, out var cts))
        {
            logger.LogInformation("Cancelling active step run {StepRunId} on request.", stepRunId);
            cts.Cancel();
            return true;
        }

        return false;
    }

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

        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activeSteps[dispatch.StepRunId] = stepCts;

        StepExecutionResult result;
        var cancelledByRequest = false;
        var acquired = false;
        try
        {
            await _concurrencyGate.WaitAsync(stepCts.Token);
            acquired = true;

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

            result = await executor.ExecuteAsync(ctx, stepCts.Token);
            result = ApplyOutcomeRules(dispatch, result);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            cancelledByRequest = true;
            logger.LogInformation("Step {StepKey} ({StepRunId}) was cancelled.", dispatch.StepKey, dispatch.StepRunId);
            result = StepExecutionResult.Fail("Step cancelled by manager request.", exitCode: -2, logOutput: "Step cancelled by manager request.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception while executing step {StepKey} ({StepType}).", dispatch.StepKey, dispatch.StepType);
            result = StepExecutionResult.Fail(ex.Message, exitCode: -1, logOutput: ex.ToString());
        }
        finally
        {
            if (acquired)
            {
                _concurrencyGate.Release();
            }

            _activeSteps.TryRemove(dispatch.StepRunId, out _);
        }

        var completedAt = DateTime.UtcNow;
        var redactedLog = SecretRedactor.Redact(result.LogOutput, dispatch.SecretsToRedact);
        var chunks = LogChunker.CompressAndChunk(Encoding.UTF8.GetBytes(redactedLog));
        await store.SavePendingLogChunksAsync(dispatch.RunId, dispatch.StepRunId, chunks, ct);

        var status = cancelledByRequest
            ? StepRunStatus.Cancelled
            : (result.Success ? StepRunStatus.Succeeded : StepRunStatus.Failed);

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

        await replayService.ReplayPendingAsync(ct);

        return receipt;
    }

    public static StepExecutionResult ApplyOutcomeRules(StepDispatchMessage dispatch, StepExecutionResult result)
    {
        var success = result.Success;
        var errorMessage = result.ErrorMessage;

        if (!string.IsNullOrWhiteSpace(dispatch.SuccessExitCodes))
        {
            var exitOk = ExitCodeRuleEvaluator.IsSuccess(dispatch.SuccessExitCodes, result.ExitCode);
            success = exitOk;
            errorMessage = exitOk ? null : $"Exit code {result.ExitCode} did not match success rule '{dispatch.SuccessExitCodes}'.";
        }

        if (!string.IsNullOrWhiteSpace(dispatch.LogMatchPattern))
        {
            try
            {
                var matched = Regex.IsMatch(
                    result.LogOutput ?? string.Empty,
                    dispatch.LogMatchPattern,
                    RegexOptions.IgnoreCase,
                    TimeSpan.FromSeconds(2));

                if (dispatch.LogMatchIndicatesFailure && matched)
                {
                    success = false;
                    errorMessage = $"Log matched failure pattern '{dispatch.LogMatchPattern}'.";
                }
                else if (!dispatch.LogMatchIndicatesFailure && !matched)
                {
                    success = false;
                    errorMessage = $"Log did not match required pattern '{dispatch.LogMatchPattern}'.";
                }
            }
            catch (RegexMatchTimeoutException)
            {
                success = false;
                errorMessage = $"Log match regex '{dispatch.LogMatchPattern}' timed out.";
            }
            catch (ArgumentException ex)
            {
                success = false;
                errorMessage = $"Invalid log match regex '{dispatch.LogMatchPattern}': {ex.Message}";
            }
        }

        return result with { Success = success, ErrorMessage = errorMessage };
    }
}
