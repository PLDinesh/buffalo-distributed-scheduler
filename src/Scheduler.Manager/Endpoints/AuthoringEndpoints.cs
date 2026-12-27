using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Scheduling;
using Scheduler.Manager.Services;
using Scheduler.Shared.Calendars;
using Scheduler.Shared.Dag;
using Scheduler.Shared.Models;

namespace Scheduler.Manager.Endpoints;

public static class AuthoringEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static void MapAuthoringEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/workflows/by-key/{key}/versions", async (string key, SchedulerDbContext db, CancellationToken ct) =>
        {
            var versions = await db.Workflows.AsNoTracking()
                .Where(w => w.Key == key)
                .OrderByDescending(w => w.Version)
                .Select(w => new
                {
                    w.Id,
                    w.Key,
                    w.Name,
                    w.Version,
                    w.IsActive,
                    w.IsArchived,
                    w.IsHeld,
                    w.FolderPath,
                    w.TagsJson,
                    w.UpdatedAtUtc
                })
                .ToListAsync(ct);

            return Results.Ok(versions);
        })
        .RequireAuthorization("Authenticated")
        .WithTags("Workflows");

        api.MapPost("/workflows/{id:guid}/rollback", async (Guid id, SchedulerDbContext db, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var target = await db.Workflows.FirstOrDefaultAsync(w => w.Id == id, ct);
            if (target is null) return Results.NotFound();

            var siblings = await db.Workflows.Where(w => w.Key == target.Key).ToListAsync(ct);
            foreach (var wf in siblings)
            {
                wf.IsActive = wf.Id == target.Id;
            }

            target.IsArchived = false;
            target.DeletedAtUtc = null;
            target.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            await audit.RecordAsync(Actor(user), "WorkflowRolledBack", "Workflow", target.Id.ToString(), new { target.Key, target.Version }, ct: ct);
            return Results.Ok(new { target.Id, target.Key, target.Version, target.IsActive });
        })
        .RequireAuthorization("Operator")
        .WithTags("Workflows");

        api.MapPost("/workflows/{id:guid}/restore", async (Guid id, SchedulerDbContext db, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var wf = await db.Workflows.FirstOrDefaultAsync(w => w.Id == id, ct);
            if (wf is null) return Results.NotFound();

            wf.IsArchived = false;
            wf.DeletedAtUtc = null;
            wf.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            await audit.RecordAsync(Actor(user), "WorkflowRestored", "Workflow", wf.Id.ToString(), new { wf.Key, wf.Version }, ct: ct);
            return Results.Ok(new { wf.Id, wf.Key, wf.Version, wf.IsArchived });
        })
        .RequireAuthorization("Operator")
        .WithTags("Workflows");

        api.MapGet("/workflows/export", async ([FromQuery] string? ids, SchedulerDbContext db, CancellationToken ct) =>
        {
            IQueryable<Workflow> query = db.Workflows.AsNoTracking()
                .Include(w => w.Steps)
                .Include(w => w.Dependencies)
                .Include(w => w.Schedules);

            if (!string.IsNullOrWhiteSpace(ids))
            {
                var parsedIds = ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
                    .Where(g => g != Guid.Empty)
                    .ToList();
                query = query.Where(w => parsedIds.Contains(w.Id));
            }
            else
            {
                query = query.Where(w => w.IsActive && !w.IsArchived);
            }

            var workflows = await query.OrderBy(w => w.Key).ToListAsync(ct);
            var bundle = new WorkflowExportBundle(
                ExportVersion: "1.0",
                ExportedAtUtc: DateTime.UtcNow,
                Workflows: workflows.Select(w =>
                {
                    var idToKey = w.Steps.ToDictionary(s => s.Id, s => s.StepKey);
                    return new ExportedWorkflow(
                        Key: w.Key,
                        Name: w.Name,
                        Description: w.Description,
                        FolderPath: w.FolderPath,
                        TagsJson: w.TagsJson,
                        VariablesJson: w.VariablesJson,
                        SlaDeadlineTime: w.SlaDeadlineTime,
                        SlaTimeZoneId: w.SlaTimeZoneId,
                        SlaMaxDurationMinutes: w.SlaMaxDurationMinutes,
                        SlaWarningPercent: w.SlaWarningPercent,
                        Steps: w.Steps.OrderBy(s => s.StepKey).Select(s => new ExportedStep(
                            s.StepKey,
                            s.Name,
                            s.StepType,
                            s.TargetSelectorJson,
                            s.InputsJson,
                            s.OutputsJson,
                            s.RetryPolicyJson,
                            s.TimeoutSeconds,
                            s.OnFailure,
                            s.JoinCondition,
                            s.IsSoftDisabled,
                            s.Priority,
                            s.RequiredResourcesJson,
                            s.SuccessExitCodes,
                            s.LogMatchPattern,
                            s.LogMatchIndicatesFailure,
                            s.PreconditionExpression,
                            s.PositionX,
                            s.PositionY)).ToList(),
                        Dependencies: w.Dependencies.Select(d => new ExportedDependency(
                            idToKey[d.StepId],
                            idToKey[d.DependsOnStepId],
                            d.Condition)).ToList(),
                        Schedules: w.Schedules.Select(sc => new ExportedSchedule(
                            sc.Name,
                            sc.TriggerType,
                            sc.ConfigJson,
                            sc.OverlapPolicy,
                            sc.IsEnabled,
                            sc.RunLastMissed)).ToList());
                }).ToList());

            return Results.Text(JsonSerializer.Serialize(bundle, JsonOptions), "application/json");
        })
        .RequireAuthorization("Authenticated")
        .WithTags("Workflows");

        api.MapPost("/workflows/import", async ([FromBody] WorkflowExportBundle bundle, SchedulerDbContext db, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var created = new List<string>();
            var updated = new List<string>();
            var errors = new List<string>();
            var now = DateTime.UtcNow;

            var calendars = await db.Calendars.AsNoTracking().Include(c => c.Holidays).ToListAsync(ct);
            var registry = new CalendarRegistry(calendars.Select(c => new BusinessCalendar(c.Code, c.Name, c.Holidays.Select(h => h.HolidayDate))));

            foreach (var item in bundle.Workflows)
            {
                var nodes = item.Steps.Select(s => new DagNode(s.StepKey, ParseJoin(s.JoinCondition))).ToList();
                var edges = item.Dependencies.Select(d => new DagEdge(d.DependsOnStepKey, d.StepKey, ParseDep(d.Condition))).ToList();
                var validation = DagValidator.Validate(new DagDefinition(nodes, edges));
                if (!validation.IsValid)
                {
                    errors.Add($"{item.Key}: {string.Join(" ", validation.Errors)}");
                    continue;
                }

                var existingVersions = await db.Workflows.Where(w => w.Key == item.Key).ToListAsync(ct);
                var nextVersion = existingVersions.Count == 0 ? 1 : existingVersions.Max(w => w.Version) + 1;
                foreach (var prev in existingVersions)
                {
                    prev.IsActive = false;
                }

                var wf = new Workflow
                {
                    Id = Guid.NewGuid(),
                    Key = item.Key,
                    Name = item.Name,
                    Description = item.Description ?? string.Empty,
                    FolderPath = string.IsNullOrWhiteSpace(item.FolderPath) ? "/" : item.FolderPath,
                    TagsJson = string.IsNullOrWhiteSpace(item.TagsJson) ? "[]" : item.TagsJson,
                    VariablesJson = string.IsNullOrWhiteSpace(item.VariablesJson) ? "[]" : item.VariablesJson,
                    SlaDeadlineTime = item.SlaDeadlineTime,
                    SlaTimeZoneId = string.IsNullOrWhiteSpace(item.SlaTimeZoneId) ? "UTC" : item.SlaTimeZoneId,
                    SlaMaxDurationMinutes = item.SlaMaxDurationMinutes,
                    SlaWarningPercent = item.SlaWarningPercent ?? 80,
                    Version = nextVersion,
                    IsActive = true,
                    IsArchived = false,
                    CreatedBy = Actor(user),
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };

                var stepsByKey = new Dictionary<string, WorkflowStep>(StringComparer.Ordinal);
                foreach (var s in item.Steps)
                {
                    var step = new WorkflowStep
                    {
                        Id = Guid.NewGuid(),
                        WorkflowId = wf.Id,
                        StepKey = s.StepKey,
                        Name = s.Name ?? s.StepKey,
                        StepType = s.StepType ?? "echo",
                        TargetSelectorJson = s.TargetSelectorJson ?? "{}",
                        InputsJson = s.InputsJson ?? "{}",
                        OutputsJson = s.OutputsJson ?? "{}",
                        RetryPolicyJson = s.RetryPolicyJson ?? "{}",
                        TimeoutSeconds = s.TimeoutSeconds ?? 300,
                        OnFailure = s.OnFailure ?? "abort",
                        JoinCondition = s.JoinCondition ?? "all_succeeded",
                        IsSoftDisabled = s.IsSoftDisabled,
                        Priority = s.Priority ?? 50,
                        RequiredResourcesJson = s.RequiredResourcesJson ?? "{}",
                        SuccessExitCodes = s.SuccessExitCodes,
                        LogMatchPattern = s.LogMatchPattern,
                        LogMatchIndicatesFailure = s.LogMatchIndicatesFailure,
                        PreconditionExpression = s.PreconditionExpression,
                        PositionX = s.PositionX,
                        PositionY = s.PositionY
                    };
                    stepsByKey[step.StepKey] = step;
                    wf.Steps.Add(step);
                }

                foreach (var d in item.Dependencies)
                {
                    wf.Dependencies.Add(new StepDependency
                    {
                        Id = Guid.NewGuid(),
                        WorkflowId = wf.Id,
                        StepId = stepsByKey[d.StepKey].Id,
                        DependsOnStepId = stepsByKey[d.DependsOnStepKey].Id,
                        Condition = d.Condition ?? "on_success"
                    });
                }

                foreach (var sc in item.Schedules ?? [])
                {
                    wf.Schedules.Add(new WorkflowSchedule
                    {
                        Id = Guid.NewGuid(),
                        WorkflowId = wf.Id,
                        Name = sc.Name,
                        TriggerType = sc.TriggerType,
                        ConfigJson = sc.ConfigJson,
                        OverlapPolicy = sc.OverlapPolicy ?? "skip",
                        IsEnabled = sc.IsEnabled,
                        RunLastMissed = sc.RunLastMissed,
                        NextRunUtc = SchedulerBackgroundService.ComputeNextRun(sc.TriggerType, sc.ConfigJson, registry, now),
                        CreatedAtUtc = now
                    });
                }

                db.Workflows.Add(wf);
                if (existingVersions.Count == 0) created.Add($"{wf.Key} v{wf.Version}");
                else updated.Add($"{wf.Key} v{wf.Version}");
            }

            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(Actor(user), "WorkflowsImported", "Workflow", "bundle", new { createdCount = created.Count, updatedCount = updated.Count, errorCount = errors.Count }, ct: ct);

            return Results.Ok(new { created, updated, errors });
        })
        .RequireAuthorization("Operator")
        .WithTags("Workflows");
    }

    private static string Actor(ClaimsPrincipal principal) =>
        principal.FindFirstValue("unique_name") ?? principal.Identity?.Name ?? "api";

    private static JoinCondition ParseJoin(string? value) => value?.ToLowerInvariant() switch
    {
        "all_completed" or "allcompleted" => JoinCondition.AllCompleted,
        "any_succeeded" or "anysucceeded" => JoinCondition.AnySucceeded,
        _ => JoinCondition.AllSucceeded
    };

    private static DependencyCondition ParseDep(string? value) => value?.ToLowerInvariant() switch
    {
        "on_completed" or "oncompleted" => DependencyCondition.OnCompleted,
        "on_failed" or "onfailed" => DependencyCondition.OnFailed,
        _ => DependencyCondition.OnSuccess
    };
}

public sealed record WorkflowExportBundle(string ExportVersion, DateTime ExportedAtUtc, IReadOnlyList<ExportedWorkflow> Workflows);

public sealed record ExportedWorkflow(
    string Key,
    string Name,
    string? Description,
    string? FolderPath,
    string? TagsJson,
    string? VariablesJson,
    string? SlaDeadlineTime,
    string? SlaTimeZoneId,
    int? SlaMaxDurationMinutes,
    int? SlaWarningPercent,
    IReadOnlyList<ExportedStep> Steps,
    IReadOnlyList<ExportedDependency> Dependencies,
    IReadOnlyList<ExportedSchedule>? Schedules = null);

public sealed record ExportedStep(
    string StepKey,
    string? Name,
    string? StepType,
    string? TargetSelectorJson,
    string? InputsJson,
    string? OutputsJson,
    string? RetryPolicyJson,
    int? TimeoutSeconds,
    string? OnFailure,
    string? JoinCondition,
    bool IsSoftDisabled = false,
    int? Priority = 50,
    string? RequiredResourcesJson = "{}",
    string? SuccessExitCodes = null,
    string? LogMatchPattern = null,
    bool LogMatchIndicatesFailure = false,
    string? PreconditionExpression = null,
    double PositionX = 0,
    double PositionY = 0);

public sealed record ExportedDependency(string StepKey, string DependsOnStepKey, string? Condition = "on_success");

public sealed record ExportedSchedule(string Name, string TriggerType, string ConfigJson, string? OverlapPolicy = "skip", bool IsEnabled = true, bool RunLastMissed = false);
