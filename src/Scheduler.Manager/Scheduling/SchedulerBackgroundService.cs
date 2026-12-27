using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Scheduler.Manager.Data;
using Scheduler.Manager.Options;
using Scheduler.Manager.Services;
using Scheduler.Shared.Calendars;
using Scheduler.Shared.Messaging;
using Scheduler.Shared.Models;

namespace Scheduler.Manager.Scheduling;

public sealed class SchedulerBackgroundService(
    IServiceScopeFactory scopeFactory,
    ILogger<SchedulerBackgroundService> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan MissedScheduleThreshold = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AgentOfflineThreshold = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(6);
    private DateTime _lastPurgeUtc = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                await EvaluateDueSchedulesAsync(now, stoppingToken);
                await DispatchDueRetriesAsync(now, stoppingToken);
                await DispatchWaitingStepsAsync(stoppingToken);
                await EvaluateSlaAsync(now, stoppingToken);
                await SweepOrphanedStepsAndAgentsAsync(now, stoppingToken);
                if (now - _lastPurgeUtc >= PurgeInterval)
                {
                    await PurgeOldHistoryAsync(now, stoppingToken);
                    _lastPurgeUtc = now;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error in scheduler background loop.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<int> EvaluateDueSchedulesAsync(DateTime utcNow, CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SchedulerDbContext>();
        var orchestrator = scope.ServiceProvider.GetRequiredService<WorkflowOrchestrator>();

        if (!await db.Database.CanConnectAsync(ct))
        {
            return 0;
        }

        var dueSchedules = await db.WorkflowSchedules
            .Include(s => s.Workflow)
            .Where(s => s.IsEnabled && (s.TriggerType == "Cron" || s.TriggerType == "BusinessCalendar"))
            .ToListAsync(ct);

        var calendars = await db.Calendars.AsNoTracking().Include(c => c.Holidays).ToListAsync(ct);
        var registry = new CalendarRegistry(
            calendars.Select(c => new BusinessCalendar(c.Code, c.Name, c.Holidays.Select(h => h.HolidayDate))),
            calendars.FirstOrDefault()?.Code);

        var triggeredCount = 0;

        foreach (var schedule in dueSchedules)
        {
            if (schedule.NextRunUtc is null)
            {
                schedule.NextRunUtc = ComputeNextRun(schedule.TriggerType, schedule.ConfigJson, registry, utcNow);
                continue;
            }

            if (schedule.NextRunUtc > utcNow)
            {
                continue;
            }

            if (schedule.Workflow.IsHeld || schedule.Workflow.IsArchived)
            {
                logger.LogInformation("Schedule {ScheduleName} skipped because workflow {WorkflowKey} is held or archived.", schedule.Name, schedule.Workflow.Key);
                schedule.NextRunUtc = ComputeNextRun(schedule.TriggerType, schedule.ConfigJson, registry, utcNow);
                continue;
            }

            var isMissed = utcNow - schedule.NextRunUtc.Value > MissedScheduleThreshold;
            if (isMissed && !schedule.RunLastMissed)
            {
                logger.LogInformation("Schedule {ScheduleName} missed window at {NextRunUtc}; RunLastMissed is false so advancing.", schedule.Name, schedule.NextRunUtc);
                schedule.NextRunUtc = ComputeNextRun(schedule.TriggerType, schedule.ConfigJson, registry, utcNow);
                continue;
            }

            var decision = await OverlapPolicyEvaluator.EvaluateAsync(db, schedule.WorkflowId, schedule.OverlapPolicy, ct);
            if (decision.ShouldStart)
            {
                await orchestrator.StartRunAsync(schedule.WorkflowId, schedule.TriggerType, $"schedule:{schedule.Name}", ct: ct);
                triggeredCount++;
            }
            else
            {
                logger.LogInformation("Schedule {ScheduleName} did not fire: {Reason}", schedule.Name, decision.Reason);
            }

            schedule.LastRunUtc = utcNow;
            schedule.NextRunUtc = ComputeNextRun(schedule.TriggerType, schedule.ConfigJson, registry, utcNow);
        }

        await db.SaveChangesAsync(ct);
        return triggeredCount;
    }

    public async Task<int> DispatchDueRetriesAsync(DateTime utcNow, CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<WorkflowOrchestrator>();
        return await orchestrator.DispatchDueRetriesAsync(utcNow, ct);
    }

    public async Task<int> DispatchWaitingStepsAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<WorkflowOrchestrator>();
        return await orchestrator.DispatchWaitingStepsAsync(ct);
    }

    public async Task<int> PurgeOldHistoryAsync(DateTime utcNow, CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SchedulerDbContext>();
        var opts = scope.ServiceProvider.GetService<IOptions<SchedulerManagerOptions>>()?.Value ?? new SchedulerManagerOptions();

        var runCutoff = utcNow.AddDays(-Math.Max(1, opts.HistoryRetentionDays));
        var auditCutoff = utcNow.AddDays(-Math.Max(1, opts.AuditRetentionDays));

        var oldRuns = await db.WorkflowRuns
            .Where(r => r.CompletedAtUtc != null && r.CompletedAtUtc < runCutoff &&
                        (r.Status == "Succeeded" || r.Status == "Failed" || r.Status == "Cancelled"))
            .ToListAsync(ct);

        var oldRunIds = oldRuns.Select(r => r.Id).ToList();
        var removed = oldRuns.Count;

        if (oldRunIds.Count > 0)
        {
            var oldChunks = await db.StepLogChunks.Where(c => oldRunIds.Contains(c.WorkflowRunId)).ToListAsync(ct);
            db.StepLogChunks.RemoveRange(oldChunks);
            db.WorkflowRuns.RemoveRange(oldRuns);
        }

        var oldReceipts = await db.ProcessedReceipts.Where(p => p.ProcessedAtUtc < runCutoff).ToListAsync(ct);
        db.ProcessedReceipts.RemoveRange(oldReceipts);

        var oldAudits = await db.AuditLogs.Where(a => a.TimestampUtc < auditCutoff).ToListAsync(ct);
        db.AuditLogs.RemoveRange(oldAudits);

        await db.SaveChangesAsync(ct);
        return removed + oldAudits.Count;
    }

    public async Task<int> EvaluateSlaAsync(DateTime utcNow, CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SchedulerDbContext>();
        var alertService = scope.ServiceProvider.GetService<AlertService>();

        var runs = await db.WorkflowRuns
            .Where(r => r.Status == "Running" && r.SlaDeadlineUtc != null && r.StartedAtUtc != null)
            .ToListAsync(ct);

        if (runs.Count == 0)
        {
            return 0;
        }

        var wfIds = runs.Select(r => r.WorkflowId).Distinct().ToList();
        var workflows = await db.Workflows.AsNoTracking().Where(w => wfIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, ct);

        var transitions = 0;
        foreach (var run in runs)
        {
            if (!workflows.TryGetValue(run.WorkflowId, out var wf))
            {
                continue;
            }

            var start = run.StartedAtUtc!.Value;
            var deadline = run.SlaDeadlineUtc!.Value;
            var totalWindow = (deadline - start).TotalSeconds;
            var elapsed = (utcNow - start).TotalSeconds;

            if (utcNow > deadline && run.SlaStatus != "Breached")
            {
                run.SlaStatus = "Breached";
                transitions++;
                if (alertService is not null)
                {
                    await alertService.RaiseAlertAsync(
                        AlertEventType.SlaBreached,
                        "Critical",
                        $"SLA breached: {wf.Key}",
                        $"Run {run.Id} exceeded its SLA deadline ({deadline:O}).",
                        wf.Id,
                        run.Id,
                        null,
                        null,
                        ct);
                }
            }
            else if (utcNow <= deadline && totalWindow > 0 && run.SlaStatus == "OnTrack")
            {
                var warnPct = Math.Clamp(wf.SlaWarningPercent, 1, 99);
                if ((elapsed / totalWindow) * 100.0 >= warnPct)
                {
                    run.SlaStatus = "Warning";
                    transitions++;
                    if (alertService is not null)
                    {
                        await alertService.RaiseAlertAsync(
                            AlertEventType.SlaWarning,
                            "Warning",
                            $"SLA warning: {wf.Key}",
                            $"Run {run.Id} reached {warnPct}% of its SLA window (deadline {deadline:O}).",
                            wf.Id,
                            run.Id,
                            null,
                            null,
                            ct);
                    }
                }
            }
        }

        if (transitions > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return transitions;
    }

    public async Task<int> SweepOrphanedStepsAndAgentsAsync(DateTime utcNow, CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SchedulerDbContext>();
        var orchestrator = scope.ServiceProvider.GetRequiredService<WorkflowOrchestrator>();
        var alertService = scope.ServiceProvider.GetService<AlertService>();

        var staleCutoff = utcNow - AgentOfflineThreshold;
        var staleAgents = await db.Agents
            .Where(a => a.Status == "Online" && a.LastHeartbeatUtc != null && a.LastHeartbeatUtc < staleCutoff)
            .ToListAsync(ct);

        foreach (var agent in staleAgents)
        {
            agent.Status = "Offline";
            agent.ActiveSteps = 0;
            if (alertService is not null)
            {
                await alertService.RaiseAlertAsync(
                    AlertEventType.AgentOffline,
                    "Critical",
                    $"Agent offline: {agent.Name}",
                    $"Agent '{agent.Name}' missed heartbeats since {agent.LastHeartbeatUtc:O}.",
                    null,
                    null,
                    null,
                    agent.Id,
                    ct);
            }
        }

        if (staleAgents.Count > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        var offlineIds = await db.Agents.AsNoTracking().Where(a => a.Status == "Offline").Select(a => a.Id).ToListAsync(ct);
        var runningSteps = await db.StepRuns
            .Include(s => s.WorkflowRun)
            .Where(s => s.Status == nameof(StepRunStatus.Running) && s.WorkflowRun.Status == "Running")
            .ToListAsync(ct);

        var stepIds = runningSteps.Select(s => s.StepId).Distinct().ToList();
        var timeouts = await db.WorkflowSteps.AsNoTracking()
            .Where(s => stepIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.TimeoutSeconds, ct);

        var swept = 0;
        foreach (var sr in runningSteps)
        {
            var agentOffline = sr.AgentId.HasValue && offlineIds.Contains(sr.AgentId.Value);
            var timeoutSec = timeouts.GetValueOrDefault(sr.StepId, 300);
            var timedOut = sr.StartedAtUtc.HasValue && utcNow > sr.StartedAtUtc.Value.AddSeconds(timeoutSec + 120);

            if (!agentOffline && !timedOut)
            {
                continue;
            }

            var reason = agentOffline
                ? "Agent went offline during step execution (orphan sweep)."
                : $"Step exceeded timeout threshold of {timeoutSec}s + 120s grace period.";

            var receipt = new StepReceiptMessage(
                IdempotencyKey: $"{sr.Id:N}:{sr.Attempt}:orphan-sweep",
                RunId: sr.WorkflowRunId,
                StepRunId: sr.Id,
                StepKey: sr.StepKey,
                AgentId: sr.AgentId ?? Guid.Empty,
                Attempt: sr.Attempt,
                Status: StepRunStatus.Failed,
                ExitCode: -1,
                ErrorMessage: reason,
                Outputs: null,
                StartedAtUtc: sr.StartedAtUtc ?? utcNow,
                CompletedAtUtc: utcNow);

            await orchestrator.ProcessReceiptAsync(receipt, ct);
            swept++;
        }

        return swept;
    }

    public static DateTime? ComputeNextRun(string triggerType, string configJson, CalendarRegistry registry, DateTime utcNow)
    {
        try
        {
            if (string.Equals(triggerType, "Cron", StringComparison.OrdinalIgnoreCase))
            {
                using var doc = JsonDocument.Parse(configJson);
                var cron = doc.RootElement.GetProperty("cron").GetString() ?? "0 9 * * *";
                var tz = doc.RootElement.TryGetProperty("timeZoneId", out var t) ? t.GetString() ?? "UTC" : "UTC";
                return ScheduleEvaluator.GetNextCronUtc(cron, tz, utcNow);
            }

            if (string.Equals(triggerType, "BusinessCalendar", StringComparison.OrdinalIgnoreCase))
            {
                var cfg = JsonSerializer.Deserialize<BusinessCalendarScheduleConfig>(configJson, JsonOptions);
                return cfg is null ? null : ScheduleEvaluator.GetNextBusinessCalendarUtc(cfg, registry, utcNow);
            }
        }
        catch
        {
            return null;
        }

        return null;
    }
}
