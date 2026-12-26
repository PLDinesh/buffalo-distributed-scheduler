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

public sealed class WorkflowOrchestrator(
    SchedulerDbContext db,
    IStepDispatcher dispatcher,
    ILogger<WorkflowOrchestrator> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<WorkflowRun> StartRunAsync(
        Guid workflowId,
        string triggerType,
        string triggeredBy,
        IReadOnlyDictionary<string, string>? triggerPayload = null,
        IReadOnlyDictionary<string, string>? manualRunParams = null,
        CancellationToken ct = default)
    {
        var workflow = await db.Workflows
            .Include(w => w.Steps)
            .Include(w => w.Dependencies)
            .FirstOrDefaultAsync(w => w.Id == workflowId, ct)
            ?? throw new KeyNotFoundException($"Workflow '{workflowId}' not found.");

        var resolvedVars = await ResolveWorkflowVariablesAsync(workflow, triggerPayload, manualRunParams, ct);
        var now = DateTime.UtcNow;

        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflow.Id,
            WorkflowVersion = workflow.Version,
            TriggerType = triggerType,
            TriggeredBy = triggeredBy,
            Status = "Running",
            VariablesSnapshotJson = JsonSerializer.Serialize(resolvedVars, JsonOptions),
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
                Status = nameof(StepRunStatus.Pending),
                InputsSnapshotJson = step.InputsJson
            });
        }

        db.WorkflowRuns.Add(run);
        await db.SaveChangesAsync(ct);

        var dag = BuildDag(workflow);
        var states = run.StepRuns.ToDictionary(s => s.StepKey, s => ParseStatus(s.Status), StringComparer.Ordinal);
        var readyKeys = DagExecutionPlanner.GetReadySteps(dag, states);

        await DispatchStepsAsync(run, workflow, readyKeys, resolvedVars, ct);
        return run;
    }

    public async Task<ReceiptProcessResult> ProcessReceiptAsync(StepReceiptMessage receipt, CancellationToken ct = default)
    {
        // Idempotency check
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

        stepRun.AgentId = receipt.AgentId;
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

        // Merge dynamic step outputs into workflow run variables
        var currentVars = DeserializeStringDict(run.VariablesSnapshotJson);
        if (receipt.Outputs is not null)
        {
            foreach (var (k, v) in receipt.Outputs)
            {
                currentVars[k] = v;
            }

            run.VariablesSnapshotJson = JsonSerializer.Serialize(currentVars, JsonOptions);
        }

        var dag = BuildDag(workflow);
        var states = run.StepRuns.ToDictionary(s => s.StepKey, s => ParseStatus(s.Status), StringComparer.Ordinal);

        // Mark skippable steps
        foreach (var skipKey in DagExecutionPlanner.GetSkippableSteps(dag, states))
        {
            var skipStep = run.StepRuns.First(s => s.StepKey == skipKey);
            skipStep.Status = nameof(StepRunStatus.Skipped);
            skipStep.CompletedAtUtc = DateTime.UtcNow;
            states[skipKey] = StepRunStatus.Skipped;
        }

        var readyKeys = DagExecutionPlanner.GetReadySteps(dag, states);
        await db.SaveChangesAsync(ct);

        await DispatchStepsAsync(run, workflow, readyKeys, currentVars, ct);

        // Finalize workflow run if all steps are terminal
        if (run.StepRuns.All(s => ParseStatus(s.Status).IsTerminal()))
        {
            var anyFailed = run.StepRuns.Any(s => ParseStatus(s.Status) == StepRunStatus.Failed);
            run.Status = anyFailed ? "Failed" : "Succeeded";
            run.CompletedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        return new ReceiptProcessResult(true, Duplicate: false, run.Status, readyKeys);
    }

    private async Task DispatchStepsAsync(
        WorkflowRun run,
        Workflow workflow,
        IReadOnlyList<string> readyKeys,
        Dictionary<string, string> variables,
        CancellationToken ct)
    {
        if (readyKeys.Count == 0)
        {
            return;
        }

        var stepDefs = workflow.Steps.ToDictionary(s => s.StepKey, StringComparer.Ordinal);

        foreach (var key in readyKeys)
        {
            var stepRun = run.StepRuns.First(s => s.StepKey == key);
            var stepDef = stepDefs[key];

            stepRun.Status = nameof(StepRunStatus.Queued);
            await db.SaveChangesAsync(ct);

            var (agentId, queue, isCoLocated) = ParseTargetSelector(stepDef.TargetSelectorJson);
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
                IsCoLocated: isCoLocated);

            await dispatcher.DispatchAsync(dispatch, ct);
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
