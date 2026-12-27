using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Shared.Calendars;
using Scheduler.Shared.Dag;
using Scheduler.Shared.Messaging;
using Scheduler.Shared.Models;
using Scheduler.Shared.Variables;

namespace Scheduler.Manager.Services;

public sealed record ReceiptProcessResult(bool Accepted, bool Duplicate, string WorkflowStatus, IReadOnlyList<string> DispatchedSteps);

public sealed record RetryPolicyConfig(int MaxAttempts = 1, int DelaySeconds = 10, double BackoffMultiplier = 2.0);

public sealed class WorkflowOrchestrator(
    SchedulerDbContext db,
    IStepDispatcher dispatcher,
    ILogger<WorkflowOrchestrator> logger,
    AlertService? alertService = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<WorkflowRun> StartRunAsync(
        Guid workflowId,
        string triggerType,
        string triggeredBy,
        IReadOnlyDictionary<string, string>? triggerPayload = null,
        IReadOnlyDictionary<string, string>? manualRunParams = null,
        bool ignoreHold = false,
        Guid? parentRunId = null,
        Guid? parentStepRunId = null,
        int nestingDepth = 0,
        CancellationToken ct = default)
    {
        var workflow = await db.Workflows
            .Include(w => w.Steps)
            .Include(w => w.Dependencies)
            .FirstOrDefaultAsync(w => w.Id == workflowId, ct)
            ?? throw new KeyNotFoundException($"Workflow '{workflowId}' not found.");

        if (workflow.IsHeld && !ignoreHold)
        {
            throw new InvalidOperationException($"Workflow '{workflow.Key}' is currently held.");
        }

        var resolvedVars = await ResolveWorkflowVariablesAsync(workflow, triggerPayload, manualRunParams, ct);
        var now = DateTime.UtcNow;
        var slaDeadline = ComputeSlaDeadlineUtc(workflow, now);

        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflow.Id,
            WorkflowVersion = workflow.Version,
            TriggerType = triggerType,
            TriggeredBy = triggeredBy,
            Status = "Running",
            VariablesSnapshotJson = JsonSerializer.Serialize(resolvedVars, JsonOptions),
            SlaDeadlineUtc = slaDeadline,
            SlaStatus = slaDeadline.HasValue ? "OnTrack" : "None",
            ParentRunId = parentRunId,
            ParentStepRunId = parentStepRunId,
            NestingDepth = nestingDepth,
            QueuedAtUtc = now,
            StartedAtUtc = now
        };

        foreach (var step in workflow.Steps.OrderBy(s => s.StepKey, StringComparer.Ordinal))
        {
            run.StepRuns.Add(new StepRun
            {
                Id = Guid.NewGuid(),
                WorkflowRunId = run.Id,
                StepId = step.Id,
                StepKey = step.StepKey,
                Attempt = 1,
                Priority = step.Priority,
                Status = nameof(StepRunStatus.Pending),
                InputsSnapshotJson = step.InputsJson
            });
        }

        db.WorkflowRuns.Add(run);
        await db.SaveChangesAsync(ct);

        var dag = BuildDag(workflow);
        var states = GetLatestStates(run);
        var readyKeys = DagExecutionPlanner.GetReadySteps(dag, states);

        await DispatchStepsAsync(run, workflow, readyKeys, resolvedVars, ct);
        await FinalizeIfCompleteAsync(run, workflow, ct);
        return run;
    }

    public async Task<ReceiptProcessResult> ProcessReceiptAsync(StepReceiptMessage receipt, CancellationToken ct = default)
    {
        if (await db.ProcessedReceipts.AnyAsync(p => p.IdempotencyKey == receipt.IdempotencyKey, ct))
        {
            var existingRun = await db.WorkflowRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == receipt.RunId, ct);
            logger.LogDebug("Ignoring duplicate receipt with idempotency key {IdempotencyKey}.", receipt.IdempotencyKey);
            return new ReceiptProcessResult(true, Duplicate: true, existingRun?.Status ?? "Unknown", []);
        }

        var run = await db.WorkflowRuns
            .Include(r => r.StepRuns)
            .FirstOrDefaultAsync(r => r.Id == receipt.RunId, ct)
            ?? throw new KeyNotFoundException($"Workflow run '{receipt.RunId}' not found.");

        var stepRun = run.StepRuns.FirstOrDefault(s => s.Id == receipt.StepRunId)
            ?? throw new KeyNotFoundException($"Step run '{receipt.StepRunId}' not found in run '{receipt.RunId}'.");

        var workflow = await db.Workflows
            .Include(w => w.Steps)
            .Include(w => w.Dependencies)
            .FirstAsync(w => w.Id == run.WorkflowId, ct);

        db.ProcessedReceipts.Add(new ProcessedReceipt
        {
            Id = Guid.NewGuid(),
            IdempotencyKey = receipt.IdempotencyKey,
            StepRunId = receipt.StepRunId,
            ProcessedAtUtc = DateTime.UtcNow
        });

        stepRun.AgentId = receipt.AgentId == Guid.Empty ? stepRun.AgentId : receipt.AgentId;
        stepRun.Status = receipt.Status.ToString();
        stepRun.ExitCode = receipt.ExitCode;
        stepRun.ErrorMessage = receipt.ErrorMessage;
        stepRun.StartedAtUtc = receipt.StartedAtUtc;
        stepRun.CompletedAtUtc = receipt.CompletedAtUtc;
        stepRun.OutputsJson = receipt.Outputs is null ? "{}" : JsonSerializer.Serialize(receipt.Outputs, JsonOptions);
        if (receipt.LogChunkCount > 0)
        {
            stepRun.LogChunkCount = Math.Max(stepRun.LogChunkCount, receipt.LogChunkCount);
        }

        var currentVars = DeserializeStringDict(run.VariablesSnapshotJson);
        if (receipt.Outputs is not null)
        {
            foreach (var (k, v) in receipt.Outputs)
            {
                currentVars[k] = v;
            }

            run.VariablesSnapshotJson = JsonSerializer.Serialize(currentVars, JsonOptions);
        }

        // Release any resource locks held by this step run
        await ReleaseResourceAllocationsAsync(stepRun.Id, ct);

        var stepDef = workflow.Steps.FirstOrDefault(s => s.StepKey == stepRun.StepKey);

        // Handle retry policy on failure before evaluating downstream steps
        if (receipt.Status == StepRunStatus.Failed && stepDef is not null && run.Status == "Running")
        {
            var retryPolicy = ParseRetryPolicy(stepDef.RetryPolicyJson);
            if (stepRun.Attempt < retryPolicy.MaxAttempts)
            {
                var delaySeconds = retryPolicy.DelaySeconds <= 0
                    ? 0
                    : retryPolicy.DelaySeconds * Math.Pow(Math.Max(1.0, retryPolicy.BackoffMultiplier), stepRun.Attempt - 1);
                var nextAttempt = new StepRun
                {
                    Id = Guid.NewGuid(),
                    WorkflowRunId = run.Id,
                    StepId = stepDef.Id,
                    StepKey = stepDef.StepKey,
                    Attempt = stepRun.Attempt + 1,
                    Priority = stepDef.Priority,
                    Status = delaySeconds <= 0 ? nameof(StepRunStatus.Pending) : nameof(StepRunStatus.WaitingRetry),
                    NextRetryAtUtc = delaySeconds <= 0 ? null : DateTime.UtcNow.AddSeconds(delaySeconds),
                    InputsSnapshotJson = stepDef.InputsJson
                };
                db.StepRuns.Add(nextAttempt);
                await db.SaveChangesAsync(ct);

                var immediate = delaySeconds <= 0 ? new List<string> { stepDef.StepKey } : new List<string>();
                if (immediate.Count > 0)
                {
                    await DispatchStepsAsync(run, workflow, immediate, currentVars, ct);
                }

                return new ReceiptProcessResult(true, Duplicate: false, run.Status, immediate);
            }

            if (alertService is not null)
            {
                await alertService.RaiseAlertAsync(
                    AlertEventType.StepFailed,
                    "Warning",
                    $"Step failed: {workflow.Key}/{stepRun.StepKey}",
                    receipt.ErrorMessage ?? $"Step '{stepRun.StepKey}' failed on attempt {stepRun.Attempt}.",
                    workflow.Id,
                    run.Id,
                    stepRun.Id,
                    stepRun.AgentId,
                    ct);
            }

            // Enforce OnFailure == abort
            if (string.Equals(stepDef.OnFailure, "abort", StringComparison.OrdinalIgnoreCase))
            {
                await AbortRemainingStepsAsync(run, $"Aborted because step '{stepRun.StepKey}' failed.", ct);
                run.Status = "Failed";
                run.ErrorMessage = receipt.ErrorMessage ?? $"Aborted due to failure in step '{stepRun.StepKey}'.";
                run.CompletedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                if (alertService is not null)
                {
                    await alertService.RaiseAlertAsync(
                        AlertEventType.RunFailed,
                        "Critical",
                        $"Workflow run failed: {workflow.Key}",
                        run.ErrorMessage,
                        workflow.Id,
                        run.Id,
                        null,
                        null,
                        ct);
                }

                await NotifyParentIfSubWorkflowAsync(run, ct);
                return new ReceiptProcessResult(true, Duplicate: false, run.Status, []);
            }
        }

        if (run.Status == "Cancelled")
        {
            await db.SaveChangesAsync(ct);
            return new ReceiptProcessResult(true, Duplicate: false, run.Status, []);
        }

        var dag = BuildDag(workflow);
        var states = GetLatestStates(run);

        foreach (var skipKey in DagExecutionPlanner.GetSkippableSteps(dag, states))
        {
            var skipStep = GetLatestStepRun(run, skipKey);
            if (skipStep is not null && skipStep.Status == nameof(StepRunStatus.Pending))
            {
                skipStep.Status = nameof(StepRunStatus.Skipped);
                skipStep.CompletedAtUtc = DateTime.UtcNow;
                states[skipKey] = StepRunStatus.Skipped;
            }
        }

        var readyKeys = DagExecutionPlanner.GetReadySteps(dag, states);
        await db.SaveChangesAsync(ct);

        var dispatched = await DispatchStepsAsync(run, workflow, readyKeys, currentVars, ct);
        await FinalizeIfCompleteAsync(run, workflow, ct);
        await DispatchWaitingStepsAsync(ct);

        return new ReceiptProcessResult(true, Duplicate: false, run.Status, dispatched);
    }

    public async Task<int> DispatchDueRetriesAsync(DateTime utcNow, CancellationToken ct = default)
    {
        var due = await db.StepRuns
            .Include(s => s.WorkflowRun)
            .Where(s => s.Status == nameof(StepRunStatus.WaitingRetry) && s.NextRetryAtUtc != null && s.NextRetryAtUtc <= utcNow)
            .ToListAsync(ct);

        if (due.Count == 0)
        {
            return 0;
        }

        var count = 0;
        foreach (var group in due.GroupBy(d => d.WorkflowRunId))
        {
            var run = await db.WorkflowRuns.Include(r => r.StepRuns).FirstOrDefaultAsync(r => r.Id == group.Key, ct);
            if (run is null || run.Status != "Running")
            {
                continue;
            }

            var workflow = await db.Workflows.Include(w => w.Steps).Include(w => w.Dependencies).FirstAsync(w => w.Id == run.WorkflowId, ct);
            var vars = DeserializeStringDict(run.VariablesSnapshotJson);
            var keys = new List<string>();
            foreach (var sr in group)
            {
                var tracked = run.StepRuns.First(x => x.Id == sr.Id);
                tracked.Status = nameof(StepRunStatus.Pending);
                tracked.NextRetryAtUtc = null;
                keys.Add(tracked.StepKey);
            }

            await db.SaveChangesAsync(ct);
            await DispatchStepsAsync(run, workflow, keys, vars, ct);
            count += keys.Count;
        }

        return count;
    }

    public async Task<WorkflowRun> CancelRunAsync(Guid runId, string actor, CancellationToken ct = default)
    {
        var run = await db.WorkflowRuns
            .Include(r => r.StepRuns)
            .FirstOrDefaultAsync(r => r.Id == runId, ct)
            ?? throw new KeyNotFoundException($"Workflow run '{runId}' not found.");

        if (run.Status is "Succeeded" or "Failed" or "Cancelled")
        {
            return run;
        }

        await AbortRemainingStepsAsync(run, $"Cancelled by {actor}.", ct);
        run.Status = "Cancelled";
        run.ErrorMessage = $"Cancelled by {actor}.";
        run.CompletedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await DispatchWaitingStepsAsync(ct);
        await NotifyParentIfSubWorkflowAsync(run, ct);
        return run;
    }

    public async Task<WorkflowRun> RetryStepAsync(Guid runId, Guid stepRunId, string actor, CancellationToken ct = default)
    {
        var run = await db.WorkflowRuns
            .Include(r => r.StepRuns)
            .FirstOrDefaultAsync(r => r.Id == runId, ct)
            ?? throw new KeyNotFoundException($"Workflow run '{runId}' not found.");

        var target = run.StepRuns.FirstOrDefault(s => s.Id == stepRunId)
            ?? throw new KeyNotFoundException($"Step run '{stepRunId}' not found.");

        var workflow = await db.Workflows
            .Include(w => w.Steps)
            .Include(w => w.Dependencies)
            .FirstAsync(w => w.Id == run.WorkflowId, ct);

        var stepDef = workflow.Steps.First(s => s.StepKey == target.StepKey);
        var maxAttempt = run.StepRuns.Where(s => s.StepKey == target.StepKey).Max(s => s.Attempt);

        var newAttempt = new StepRun
        {
            Id = Guid.NewGuid(),
            WorkflowRunId = run.Id,
            StepId = stepDef.Id,
            StepKey = stepDef.StepKey,
            Attempt = maxAttempt + 1,
            Priority = stepDef.Priority,
            Status = nameof(StepRunStatus.Pending),
            InputsSnapshotJson = stepDef.InputsJson
        };
        db.StepRuns.Add(newAttempt);

        // Reset downstream terminal steps (Failed/Skipped/Cancelled) by adding fresh Pending attempts
        var downstream = CollectDownstreamKeys(workflow, target.StepKey);
        foreach (var dsKey in downstream)
        {
            var latest = GetLatestStepRun(run, dsKey);
            if (latest is not null && ParseStatus(latest.Status) is StepRunStatus.Failed or StepRunStatus.Skipped or StepRunStatus.Cancelled)
            {
                var dsDef = workflow.Steps.First(s => s.StepKey == dsKey);
                var dsMax = run.StepRuns.Where(s => s.StepKey == dsKey).Max(s => s.Attempt);
                db.StepRuns.Add(new StepRun
                {
                    Id = Guid.NewGuid(),
                    WorkflowRunId = run.Id,
                    StepId = dsDef.Id,
                    StepKey = dsDef.StepKey,
                    Attempt = dsMax + 1,
                    Priority = dsDef.Priority,
                    Status = nameof(StepRunStatus.Pending),
                    InputsSnapshotJson = dsDef.InputsJson
                });
            }
        }

        run.Status = "Running";
        run.CompletedAtUtc = null;
        run.ErrorMessage = null;
        await db.SaveChangesAsync(ct);

        var vars = DeserializeStringDict(run.VariablesSnapshotJson);
        await DispatchStepsAsync(run, workflow, [target.StepKey], vars, ct);
        logger.LogInformation("Operator {Actor} retried step {StepKey} in run {RunId} (attempt {Attempt}).", actor, target.StepKey, runId, newAttempt.Attempt);
        return run;
    }

    public async Task<WorkflowRun> OverrideStepStatusAsync(
        Guid runId,
        Guid stepRunId,
        StepRunStatus newStatus,
        string actor,
        string? reason,
        CancellationToken ct = default)
    {
        var run = await db.WorkflowRuns
            .Include(r => r.StepRuns)
            .FirstOrDefaultAsync(r => r.Id == runId, ct)
            ?? throw new KeyNotFoundException($"Workflow run '{runId}' not found.");

        var stepRun = run.StepRuns.FirstOrDefault(s => s.Id == stepRunId)
            ?? throw new KeyNotFoundException($"Step run '{stepRunId}' not found.");

        var workflow = await db.Workflows
            .Include(w => w.Steps)
            .Include(w => w.Dependencies)
            .FirstAsync(w => w.Id == run.WorkflowId, ct);

        stepRun.Status = newStatus.ToString();
        stepRun.CompletedAtUtc ??= DateTime.UtcNow;
        stepRun.ErrorMessage = newStatus == StepRunStatus.Succeeded
            ? null
            : (string.IsNullOrWhiteSpace(reason) ? $"Overridden to {newStatus} by {actor}." : reason);

        await ReleaseResourceAllocationsAsync(stepRun.Id, ct);

        run.Status = "Running";
        run.CompletedAtUtc = null;

        var dag = BuildDag(workflow);
        var states = GetLatestStates(run);

        foreach (var skipKey in DagExecutionPlanner.GetSkippableSteps(dag, states))
        {
            var skipStep = GetLatestStepRun(run, skipKey);
            if (skipStep is not null && skipStep.Status == nameof(StepRunStatus.Pending))
            {
                skipStep.Status = nameof(StepRunStatus.Skipped);
                skipStep.CompletedAtUtc = DateTime.UtcNow;
                states[skipKey] = StepRunStatus.Skipped;
            }
        }

        var readyKeys = DagExecutionPlanner.GetReadySteps(dag, states);
        await db.SaveChangesAsync(ct);

        var vars = DeserializeStringDict(run.VariablesSnapshotJson);
        await DispatchStepsAsync(run, workflow, readyKeys, vars, ct);
        await FinalizeIfCompleteAsync(run, workflow, ct);
        await DispatchWaitingStepsAsync(ct);
        logger.LogInformation("Operator {Actor} overrode step {StepKey} in run {RunId} to {NewStatus}.", actor, stepRun.StepKey, runId, newStatus);
        return run;
    }

    private async Task AbortRemainingStepsAsync(WorkflowRun run, string reason, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var cancelTasks = new List<Task>();

        foreach (var latest in GetLatestStepRuns(run))
        {
            var status = ParseStatus(latest.Status);
            if (status.IsTerminal())
            {
                continue;
            }

            if (status == StepRunStatus.Running && latest.AgentId.HasValue)
            {
                cancelTasks.Add(dispatcher.CancelAsync(latest.AgentId.Value, new StepCancelMessage(run.Id, latest.Id, reason), ct));
            }

            await ReleaseResourceAllocationsAsync(latest.Id, ct);
            latest.Status = nameof(StepRunStatus.Cancelled);
            latest.CompletedAtUtc = now;
            latest.ErrorMessage = reason;
        }

        if (cancelTasks.Count > 0)
        {
            await Task.WhenAll(cancelTasks);
        }
    }

    public async Task<int> DispatchWaitingStepsAsync(CancellationToken ct = default)
    {
        var waiting = await db.StepRuns
            .Include(s => s.WorkflowRun)
            .Where(s => s.Status == nameof(StepRunStatus.WaitingResource) && s.WorkflowRun.Status == "Running")
            .OrderByDescending(s => s.Priority)
            .ThenBy(s => s.WorkflowRun.QueuedAtUtc)
            .ToListAsync(ct);

        if (waiting.Count == 0)
        {
            return 0;
        }

        var dispatchedCount = 0;
        foreach (var group in waiting.GroupBy(w => w.WorkflowRunId))
        {
            var run = await db.WorkflowRuns.Include(r => r.StepRuns).FirstOrDefaultAsync(r => r.Id == group.Key, ct);
            if (run is null || run.Status != "Running")
            {
                continue;
            }

            var workflow = await db.Workflows.Include(w => w.Steps).Include(w => w.Dependencies).FirstAsync(w => w.Id == run.WorkflowId, ct);
            var vars = DeserializeStringDict(run.VariablesSnapshotJson);
            var keys = new List<string>();
            foreach (var sr in group)
            {
                var tracked = run.StepRuns.First(x => x.Id == sr.Id);
                tracked.Status = nameof(StepRunStatus.Pending);
                keys.Add(tracked.StepKey);
            }

            await db.SaveChangesAsync(ct);
            var result = await DispatchStepsAsync(run, workflow, keys, vars, ct);
            await FinalizeIfCompleteAsync(run, workflow, ct);
            dispatchedCount += result.Count;
        }

        return dispatchedCount;
    }

    private async Task ReleaseResourceAllocationsAsync(Guid stepRunId, CancellationToken ct)
    {
        var allocs = await db.ResourceAllocations.Where(a => a.StepRunId == stepRunId).ToListAsync(ct);
        if (allocs.Count > 0)
        {
            db.ResourceAllocations.RemoveRange(allocs);
        }
    }

    private async Task<IReadOnlyList<string>> DispatchStepsAsync(
        WorkflowRun run,
        Workflow workflow,
        IReadOnlyList<string> readyKeys,
        Dictionary<string, string> variables,
        CancellationToken ct)
    {
        if (readyKeys.Count == 0)
        {
            return [];
        }

        var dispatched = new List<string>();
        var stepDefs = workflow.Steps.ToDictionary(s => s.StepKey, StringComparer.Ordinal);
        var orderedKeys = readyKeys
            .OrderByDescending(k => stepDefs[k].Priority + (run.SlaStatus is "Warning" or "Breached" ? 20 : 0))
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();

        var advancedWithoutDispatch = false;

        foreach (var key in orderedKeys)
        {
            var stepRun = GetLatestStepRun(run, key);
            if (stepRun is null || stepRun.Status != nameof(StepRunStatus.Pending))
            {
                continue;
            }

            var stepDef = stepDefs[key];

            // Soft-disable: skip payload and mark succeeded so downstream triggers continue
            if (stepDef.IsSoftDisabled)
            {
                stepRun.Status = nameof(StepRunStatus.Succeeded);
                stepRun.StartedAtUtc = DateTime.UtcNow;
                stepRun.CompletedAtUtc = DateTime.UtcNow;
                stepRun.ExitCode = 0;
                stepRun.OutputsJson = "{\"softDisabled\":\"true\"}";
                advancedWithoutDispatch = true;
                dispatched.Add(key);
                continue;
            }

            // Precondition expression check
            if (!string.IsNullOrWhiteSpace(stepDef.PreconditionExpression) &&
                !ConditionEvaluator.Evaluate(stepDef.PreconditionExpression, variables))
            {
                stepRun.Status = nameof(StepRunStatus.Skipped);
                stepRun.CompletedAtUtc = DateTime.UtcNow;
                stepRun.OutputsJson = "{\"skippedByPrecondition\":\"true\"}";
                advancedWithoutDispatch = true;
                continue;
            }

            // Manager-side sub-workflow execution (trigger_workflow)
            if (string.Equals(stepDef.StepType, "trigger_workflow", StringComparison.OrdinalIgnoreCase))
            {
                if (run.NestingDepth >= 5)
                {
                    stepRun.Status = nameof(StepRunStatus.Failed);
                    stepRun.CompletedAtUtc = DateTime.UtcNow;
                    stepRun.ErrorMessage = "Maximum sub-workflow nesting depth (5) exceeded.";
                    advancedWithoutDispatch = true;
                    continue;
                }

                var (childKey, waitForCompletion, childOverrides) = ParseSubWorkflowInputs(stepDef.InputsJson);
                if (string.IsNullOrWhiteSpace(childKey))
                {
                    stepRun.Status = nameof(StepRunStatus.Failed);
                    stepRun.CompletedAtUtc = DateTime.UtcNow;
                    stepRun.ErrorMessage = "Sub-workflow step requires 'workflowKey' in inputsJson.";
                    advancedWithoutDispatch = true;
                    continue;
                }

                var targetWf = await db.Workflows.AsNoTracking()
                    .Where(w => w.Key == childKey && w.IsActive && !w.IsArchived)
                    .OrderByDescending(w => w.Version)
                    .FirstOrDefaultAsync(ct);

                if (targetWf is null)
                {
                    stepRun.Status = nameof(StepRunStatus.Failed);
                    stepRun.CompletedAtUtc = DateTime.UtcNow;
                    stepRun.ErrorMessage = $"Sub-workflow '{childKey}' not found or inactive.";
                    advancedWithoutDispatch = true;
                    continue;
                }

                var childVars = new Dictionary<string, string>(variables, StringComparer.Ordinal);
                foreach (var (k, v) in childOverrides)
                {
                    childVars[k] = v;
                }

                stepRun.Status = nameof(StepRunStatus.Running);
                stepRun.StartedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                var childRun = await StartRunAsync(
                    targetWf.Id,
                    "SubWorkflow",
                    $"parent-run:{run.Id}",
                    triggerPayload: childVars,
                    parentRunId: run.Id,
                    parentStepRunId: stepRun.Id,
                    nestingDepth: run.NestingDepth + 1,
                    ct: ct);

                if (!waitForCompletion)
                {
                    stepRun.Status = nameof(StepRunStatus.Succeeded);
                    stepRun.ExitCode = 0;
                    stepRun.CompletedAtUtc = DateTime.UtcNow;
                    stepRun.OutputsJson = JsonSerializer.Serialize(new Dictionary<string, string>
                    {
                        ["childRunId"] = childRun.Id.ToString(),
                        ["childStatus"] = childRun.Status
                    }, JsonOptions);
                    advancedWithoutDispatch = true;
                }
                else if (stepRun.Status == nameof(StepRunStatus.Running))
                {
                    stepRun.OutputsJson = JsonSerializer.Serialize(new Dictionary<string, string>
                    {
                        ["childRunId"] = childRun.Id.ToString()
                    }, JsonOptions);
                    await db.SaveChangesAsync(ct);
                }

                dispatched.Add(key);
                continue;
            }

            var (agentId, queue, isCoLocated) = ParseTargetSelector(stepDef.TargetSelectorJson);
            stepRun.AssignedQueue = queue;

            // Managed ExecutionQueue gate (Closed / Paused / MaxConcurrency / LeastBusy)
            if (!string.IsNullOrWhiteSpace(queue))
            {
                var managedQueue = await db.ExecutionQueues.AsNoTracking()
                    .FirstOrDefaultAsync(q => q.Name == queue, ct);

                if (managedQueue is not null)
                {
                    if (string.Equals(managedQueue.State, "Closed", StringComparison.OrdinalIgnoreCase))
                    {
                        stepRun.Status = nameof(StepRunStatus.Failed);
                        stepRun.CompletedAtUtc = DateTime.UtcNow;
                        stepRun.ErrorMessage = $"Queue '{queue}' is closed.";
                        advancedWithoutDispatch = true;
                        continue;
                    }

                    if (string.Equals(managedQueue.State, "Paused", StringComparison.OrdinalIgnoreCase))
                    {
                        stepRun.Status = nameof(StepRunStatus.WaitingResource);
                        await db.SaveChangesAsync(ct);
                        continue;
                    }

                    var activeInQueue = await db.StepRuns.CountAsync(s =>
                        s.AssignedQueue == queue &&
                        (s.Status == nameof(StepRunStatus.Queued) || s.Status == nameof(StepRunStatus.Running)), ct);

                    if (activeInQueue >= managedQueue.MaxConcurrency)
                    {
                        stepRun.Status = nameof(StepRunStatus.WaitingResource);
                        await db.SaveChangesAsync(ct);
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(agentId) &&
                        string.Equals(managedQueue.DispatchStrategy, "LeastBusy", StringComparison.OrdinalIgnoreCase))
                    {
                        var candidateAgents = await db.Agents.AsNoTracking()
                            .Where(a => a.Status == "Online" && a.ActiveSteps < a.MaxConcurrentSteps)
                            .OrderBy(a => a.ActiveSteps)
                            .ThenBy(a => a.Name)
                            .ToListAsync(ct);

                        var chosen = candidateAgents.FirstOrDefault(a => AgentMatchesQueue(a.QueuesJson, queue));
                        if (chosen is not null)
                        {
                            agentId = chosen.Id.ToString();
                        }
                    }
                }
            }

            // Named ResourceLock gate
            var requiredResources = ParseResourceRequirements(stepDef.RequiredResourcesJson);
            if (requiredResources.Count > 0)
            {
                var canAllocate = true;
                var toAllocate = new List<(ResourceLock Lock, int Units)>();

                foreach (var (resName, unitsNeeded) in requiredResources)
                {
                    if (unitsNeeded <= 0) continue;
                    var resLock = await db.ResourceLocks.AsNoTracking().FirstOrDefaultAsync(r => r.Name == resName, ct);
                    if (resLock is null) continue;

                    var allocatedUnits = await db.ResourceAllocations
                        .Where(a => a.ResourceLockId == resLock.Id)
                        .SumAsync(a => (int?)a.Units, ct) ?? 0;

                    if (resLock.TotalUnits - allocatedUnits < unitsNeeded)
                    {
                        canAllocate = false;
                        break;
                    }

                    toAllocate.Add((resLock, unitsNeeded));
                }

                if (!canAllocate)
                {
                    stepRun.Status = nameof(StepRunStatus.WaitingResource);
                    await db.SaveChangesAsync(ct);
                    continue;
                }

                foreach (var (resLock, unitsNeeded) in toAllocate)
                {
                    db.ResourceAllocations.Add(new ResourceAllocation
                    {
                        Id = Guid.NewGuid(),
                        ResourceLockId = resLock.Id,
                        WorkflowRunId = run.Id,
                        StepRunId = stepRun.Id,
                        Units = unitsNeeded,
                        AllocatedAtUtc = DateTime.UtcNow
                    });
                }
            }

            stepRun.Status = nameof(StepRunStatus.Queued);
            await db.SaveChangesAsync(ct);

            var priorityBoost = run.SlaStatus is "Warning" or "Breached" ? 20 : 0;
            var dispatch = new StepDispatchMessage(
                RunId: run.Id,
                StepRunId: stepRun.Id,
                StepId: stepDef.Id,
                StepKey: stepDef.StepKey,
                StepType: stepDef.StepType,
                Attempt: stepRun.Attempt,
                TimeoutSeconds: stepDef.TimeoutSeconds,
                InputsJson: stepDef.InputsJson,
                Variables: variables,
                TargetAgentId: agentId,
                TargetQueue: queue,
                IsCoLocated: isCoLocated,
                SuccessExitCodes: stepDef.SuccessExitCodes,
                LogMatchPattern: stepDef.LogMatchPattern,
                LogMatchIndicatesFailure: stepDef.LogMatchIndicatesFailure,
                Priority: Math.Clamp(stepDef.Priority + priorityBoost, 1, 100));

            await dispatcher.DispatchAsync(dispatch, ct);
            dispatched.Add(key);
        }

        if (advancedWithoutDispatch)
        {
            await db.SaveChangesAsync(ct);
            var dag = BuildDag(workflow);
            var states = GetLatestStates(run);
            foreach (var skipKey in DagExecutionPlanner.GetSkippableSteps(dag, states))
            {
                var skipStep = GetLatestStepRun(run, skipKey);
                if (skipStep is not null && skipStep.Status == nameof(StepRunStatus.Pending))
                {
                    skipStep.Status = nameof(StepRunStatus.Skipped);
                    skipStep.CompletedAtUtc = DateTime.UtcNow;
                    states[skipKey] = StepRunStatus.Skipped;
                }
            }
            await db.SaveChangesAsync(ct);
            var nextReady = DagExecutionPlanner.GetReadySteps(dag, states);
            var more = await DispatchStepsAsync(run, workflow, nextReady, variables, ct);
            dispatched.AddRange(more);
        }

        return dispatched;
    }

    private static Dictionary<string, int> ParseResourceRequirements(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}")
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, int>>(json, JsonOptions) ?? new(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static bool AgentMatchesQueue(string queuesJson, string queueName)
    {
        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(queuesJson, JsonOptions);
            return list is not null && list.Any(q => string.Equals(q, queueName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private async Task FinalizeIfCompleteAsync(WorkflowRun run, Workflow workflow, CancellationToken ct)
    {
        if (run.Status != "Running")
        {
            return;
        }

        var latestRuns = GetLatestStepRuns(run);
        if (latestRuns.Count == 0 || !latestRuns.All(s => ParseStatus(s.Status).IsTerminal()))
        {
            return;
        }

        var stepDefs = workflow.Steps.ToDictionary(s => s.StepKey, StringComparer.Ordinal);
        var hasBlockingFailure = latestRuns.Any(s =>
            ParseStatus(s.Status) == StepRunStatus.Failed &&
            (!stepDefs.TryGetValue(s.StepKey, out var def) ||
             !string.Equals(def.OnFailure, "continue_on_error", StringComparison.OrdinalIgnoreCase)));

        run.Status = hasBlockingFailure ? "Failed" : "Succeeded";
        run.CompletedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        if (alertService is not null)
        {
            await alertService.RaiseAlertAsync(
                hasBlockingFailure ? AlertEventType.RunFailed : AlertEventType.RunSucceeded,
                hasBlockingFailure ? "Critical" : "Info",
                hasBlockingFailure ? $"Workflow run failed: {workflow.Key}" : $"Workflow run succeeded: {workflow.Key}",
                $"Run {run.Id} finished with status {run.Status}.",
                workflow.Id,
                run.Id,
                null,
                null,
                ct);
        }

        await NotifyParentIfSubWorkflowAsync(run, ct);
    }

    private async Task NotifyParentIfSubWorkflowAsync(WorkflowRun childRun, CancellationToken ct)
    {
        if (!childRun.ParentRunId.HasValue || !childRun.ParentStepRunId.HasValue)
        {
            return;
        }

        var parentReceipt = new StepReceiptMessage(
            IdempotencyKey: $"subwf:{childRun.Id:N}:terminal",
            RunId: childRun.ParentRunId.Value,
            StepRunId: childRun.ParentStepRunId.Value,
            StepKey: "sub_workflow",
            AgentId: Guid.Empty,
            Attempt: 1,
            Status: childRun.Status == "Succeeded" ? StepRunStatus.Succeeded : StepRunStatus.Failed,
            ExitCode: childRun.Status == "Succeeded" ? 0 : 1,
            ErrorMessage: childRun.Status == "Succeeded" ? null : (childRun.ErrorMessage ?? $"Child workflow run ended with status {childRun.Status}."),
            Outputs: new Dictionary<string, string>
            {
                ["childRunId"] = childRun.Id.ToString(),
                ["childStatus"] = childRun.Status
            },
            StartedAtUtc: childRun.StartedAtUtc ?? DateTime.UtcNow,
            CompletedAtUtc: childRun.CompletedAtUtc ?? DateTime.UtcNow);

        await ProcessReceiptAsync(parentReceipt, ct);
    }

    private static (string? WorkflowKey, bool WaitForCompletion, Dictionary<string, string> Variables) ParseSubWorkflowInputs(string json)
    {
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var root = doc.RootElement;
            var key = root.TryGetProperty("workflowKey", out var k) ? k.GetString() : null;
            var wait = !root.TryGetProperty("waitForCompletion", out var w) || w.GetBoolean();
            if (root.TryGetProperty("variables", out var v) && v.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in v.EnumerateObject())
                {
                    overrides[prop.Name] = prop.Value.ToString();
                }
            }

            return (key, wait, overrides);
        }
        catch
        {
            return (null, true, overrides);
        }
    }

    private async Task<Dictionary<string, string>> ResolveWorkflowVariablesAsync(
        Workflow workflow,
        IReadOnlyDictionary<string, string>? triggerPayload,
        IReadOnlyDictionary<string, string>? manualRunParams,
        CancellationToken ct)
    {
        var calendars = await db.Calendars.AsNoTracking().Include(c => c.Holidays).ToListAsync(ct);
        var registry = new CalendarRegistry(
            calendars.Select(c => new BusinessCalendar(c.Code, c.Name, c.Holidays.Select(h => h.HolidayDate))),
            defaultCalendarCode: calendars.FirstOrDefault()?.Code);

        var evaluator = new FormulaEvaluator(registry);
        var resolver = new VariableResolver(evaluator);

        List<VariableDefinition> defs;
        try
        {
            defs = JsonSerializer.Deserialize<List<VariableDefinition>>(workflow.VariablesJson, JsonOptions) ?? [];
        }
        catch
        {
            defs = [];
        }

        var resolved = resolver.Resolve(defs, DateOnly.FromDateTime(DateTime.UtcNow), triggerPayload, manualRunParams);
        return resolved.ToDictionary(kv => kv.Key, kv => kv.Value.AsString(), StringComparer.Ordinal);
    }

    private static DateTime? ComputeSlaDeadlineUtc(Workflow workflow, DateTime startUtc)
    {
        if (workflow.SlaMaxDurationMinutes is > 0)
        {
            return startUtc.AddMinutes(workflow.SlaMaxDurationMinutes.Value);
        }

        if (!string.IsNullOrWhiteSpace(workflow.SlaDeadlineTime) && TimeOnly.TryParse(workflow.SlaDeadlineTime, out var deadlineTime))
        {
            TimeZoneInfo tz;
            try
            {
                tz = TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(workflow.SlaTimeZoneId) ? "UTC" : workflow.SlaTimeZoneId);
            }
            catch
            {
                tz = TimeZoneInfo.Utc;
            }

            var localStart = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc), tz);
            var candidateLocal = localStart.Date.Add(deadlineTime.ToTimeSpan());
            if (candidateLocal <= localStart)
            {
                candidateLocal = candidateLocal.AddDays(1);
            }

            return TimeZoneInfo.ConvertTimeToUtc(candidateLocal, tz);
        }

        return null;
    }

    private static List<StepRun> GetLatestStepRuns(WorkflowRun run) =>
        run.StepRuns
            .GroupBy(s => s.StepKey, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(x => x.Attempt).First())
            .ToList();

    private static StepRun? GetLatestStepRun(WorkflowRun run, string stepKey) =>
        run.StepRuns
            .Where(s => s.StepKey == stepKey)
            .OrderByDescending(x => x.Attempt)
            .FirstOrDefault();

    private static Dictionary<string, StepRunStatus> GetLatestStates(WorkflowRun run) =>
        GetLatestStepRuns(run).ToDictionary(s => s.StepKey, s => ParseStatus(s.Status), StringComparer.Ordinal);

    private static HashSet<string> CollectDownstreamKeys(Workflow workflow, string startStepKey)
    {
        var idToKey = workflow.Steps.ToDictionary(s => s.Id, s => s.StepKey);
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var dep in workflow.Dependencies)
        {
            var from = idToKey[dep.DependsOnStepId];
            var to = idToKey[dep.StepId];
            if (!adjacency.TryGetValue(from, out var list))
            {
                list = [];
                adjacency[from] = list;
            }
            list.Add(to);
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(startStepKey);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!adjacency.TryGetValue(current, out var nextList)) continue;
            foreach (var next in nextList)
            {
                if (visited.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return visited;
    }

    private static RetryPolicyConfig ParseRetryPolicy(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}")
        {
            return new RetryPolicyConfig();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<RetryPolicyConfig>(json, JsonOptions);
            return parsed is null
                ? new RetryPolicyConfig()
                : parsed with { MaxAttempts = Math.Max(1, parsed.MaxAttempts) };
        }
        catch
        {
            return new RetryPolicyConfig();
        }
    }

    private static DagDefinition BuildDag(Workflow workflow)
    {
        var idToKey = workflow.Steps.ToDictionary(s => s.Id, s => s.StepKey);
        var nodes = workflow.Steps
            .Select(s => new DagNode(s.StepKey, ParseJoinCondition(s.JoinCondition)))
            .ToList();
        var edges = workflow.Dependencies
            .Select(d => new DagEdge(idToKey[d.DependsOnStepId], idToKey[d.StepId], ParseDependencyCondition(d.Condition)))
            .ToList();
        return new DagDefinition(nodes, edges);
    }

    private static (string? AgentId, string? Queue, bool IsCoLocated) ParseTargetSelector(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? agentId = root.TryGetProperty("agent_id", out var a) ? a.GetString() : null;
            string? queue = root.TryGetProperty("queue_name", out var q) ? q.GetString() : null;
            var mode = root.TryGetProperty("mode", out var m) ? m.GetString() : null;
            var isCoLocated = string.Equals(mode, "co-located", StringComparison.OrdinalIgnoreCase);
            return (agentId, queue, isCoLocated);
        }
        catch
        {
            return (null, null, true);
        }
    }

    private static Dictionary<string, string> DeserializeStringDict(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions) ?? new(StringComparer.Ordinal);
        }
        catch
        {
            return new(StringComparer.Ordinal);
        }
    }

    private static StepRunStatus ParseStatus(string value) =>
        Enum.TryParse<StepRunStatus>(value, ignoreCase: true, out var status) ? status : StepRunStatus.Pending;

    private static JoinCondition ParseJoinCondition(string? value) => value?.ToLowerInvariant() switch
    {
        "all_completed" or "allcompleted" => JoinCondition.AllCompleted,
        "any_succeeded" or "anysucceeded" => JoinCondition.AnySucceeded,
        _ => JoinCondition.AllSucceeded
    };

    private static DependencyCondition ParseDependencyCondition(string? value) => value?.ToLowerInvariant() switch
    {
        "on_completed" or "oncompleted" => DependencyCondition.OnCompleted,
        "on_failed" or "onfailed" => DependencyCondition.OnFailed,
        _ => DependencyCondition.OnSuccess
    };
}
