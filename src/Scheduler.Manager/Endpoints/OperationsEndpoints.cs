using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Services;
using Scheduler.Shared.Models;

namespace Scheduler.Manager.Endpoints;

public static class OperationsEndpoints
{
    public static void MapOperationsEndpoints(this RouteGroupBuilder api)
    {
        // --- Workflow Hold / Release ---
        api.MapPost("/workflows/{id:guid}/hold", async (Guid id, SchedulerDbContext db, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var wf = await db.Workflows.FirstOrDefaultAsync(w => w.Id == id, ct);
            if (wf is null) return Results.NotFound();

            wf.IsHeld = true;
            wf.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(Actor(user), "WorkflowHeld", "Workflow", wf.Id.ToString(), new { wf.Key }, ct: ct);
            return Results.Ok(new { wf.Id, wf.Key, wf.IsHeld });
        })
        .RequireAuthorization("Operator")
        .WithTags("Workflows");

        api.MapPost("/workflows/{id:guid}/release", async (Guid id, SchedulerDbContext db, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var wf = await db.Workflows.FirstOrDefaultAsync(w => w.Id == id, ct);
            if (wf is null) return Results.NotFound();

            wf.IsHeld = false;
            wf.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(Actor(user), "WorkflowReleased", "Workflow", wf.Id.ToString(), new { wf.Key }, ct: ct);
            return Results.Ok(new { wf.Id, wf.Key, wf.IsHeld });
        })
        .RequireAuthorization("Operator")
        .WithTags("Workflows");

        // --- Run Controls ---
        api.MapPost("/runs/{id:guid}/cancel", async (Guid id, WorkflowOrchestrator orchestrator, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            try
            {
                var actor = Actor(user);
                var run = await orchestrator.CancelRunAsync(id, actor, ct);
                await audit.RecordAsync(actor, "RunCancelled", "WorkflowRun", run.Id.ToString(), ct: ct);
                return Results.Ok(new { run.Id, run.Status, run.CompletedAtUtc });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Problem(title: "Run not found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
            }
        })
        .RequireAuthorization("Operator")
        .WithTags("Runs");

        api.MapPost("/runs/{id:guid}/steps/{stepRunId:guid}/retry", async (Guid id, Guid stepRunId, WorkflowOrchestrator orchestrator, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            try
            {
                var actor = Actor(user);
                var run = await orchestrator.RetryStepAsync(id, stepRunId, actor, ct);
                await audit.RecordAsync(actor, "StepRetried", "StepRun", stepRunId.ToString(), new { runId = id }, ct: ct);
                return Results.Ok(new { run.Id, run.Status });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Problem(title: "Run or step not found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
            }
        })
        .RequireAuthorization("Operator")
        .WithTags("Runs");

        api.MapPost("/runs/{id:guid}/steps/{stepRunId:guid}/override-status", async (
            Guid id,
            Guid stepRunId,
            [FromBody] OverrideStepStatusRequest req,
            WorkflowOrchestrator orchestrator,
            AuditLogService audit,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            if (!Enum.TryParse<StepRunStatus>(req.Status, ignoreCase: true, out var status) || !status.IsTerminal())
            {
                return Results.Problem(
                    title: "Invalid status",
                    detail: "Status must be one of: Succeeded, Failed, Skipped, Cancelled.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var actor = Actor(user);
                var run = await orchestrator.OverrideStepStatusAsync(id, stepRunId, status, actor, req.Reason, ct);
                await audit.RecordAsync(actor, "StepStatusOverridden", "StepRun", stepRunId.ToString(), new { runId = id, status = status.ToString(), req.Reason }, ct: ct);
                return Results.Ok(new { run.Id, run.Status });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Problem(title: "Run or step not found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
            }
        })
        .RequireAuthorization("Operator")
        .WithTags("Runs");

        // --- Alerts Inbox ---
        api.MapGet("/alerts", async ([FromQuery] string? status, SchedulerDbContext db, CancellationToken ct) =>
        {
            var query = db.AlertInstances.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(status))
            {
                query = query.Where(a => a.Status == status);
            }

            var alerts = await query.OrderByDescending(a => a.CreatedAtUtc).Take(200).ToListAsync(ct);
            return Results.Ok(alerts);
        })
        .RequireAuthorization("Authenticated")
        .WithTags("Alerts");

        api.MapPost("/alerts/{id:guid}/acknowledge", async (Guid id, SchedulerDbContext db, ClaimsPrincipal user, AuditLogService audit, CancellationToken ct) =>
        {
            var alert = await db.AlertInstances.FirstOrDefaultAsync(a => a.Id == id, ct);
            if (alert is null) return Results.NotFound();

            var actor = Actor(user);
            alert.Status = nameof(AlertStatus.Acknowledged);
            alert.AcknowledgedBy = actor;
            alert.AcknowledgedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(actor, "AlertAcknowledged", "AlertInstance", alert.Id.ToString(), ct: ct);
            return Results.Ok(alert);
        })
        .RequireAuthorization("Operator")
        .WithTags("Alerts");

        api.MapPost("/alerts/{id:guid}/resolve", async (Guid id, SchedulerDbContext db, ClaimsPrincipal user, AuditLogService audit, CancellationToken ct) =>
        {
            var alert = await db.AlertInstances.FirstOrDefaultAsync(a => a.Id == id, ct);
            if (alert is null) return Results.NotFound();

            var actor = Actor(user);
            alert.Status = nameof(AlertStatus.Resolved);
            alert.ResolvedBy = actor;
            alert.ResolvedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(actor, "AlertResolved", "AlertInstance", alert.Id.ToString(), ct: ct);
            return Results.Ok(alert);
        })
        .RequireAuthorization("Operator")
        .WithTags("Alerts");

        // --- Alert Rules ---
        api.MapGet("/alert-rules", async (SchedulerDbContext db, CancellationToken ct) =>
            Results.Ok(await db.AlertRules.AsNoTracking().OrderBy(r => r.Name).ToListAsync(ct)))
            .RequireAuthorization("Authenticated")
            .WithTags("Alerts");

        api.MapPost("/alert-rules", async ([FromBody] CreateAlertRuleRequest req, SchedulerDbContext db, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (!Enum.TryParse<AlertEventType>(req.EventType, ignoreCase: true, out var eventType))
            {
                return Results.Problem(title: "Invalid event type", detail: $"Unknown alert event type '{req.EventType}'.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (!Enum.TryParse<AlertChannelType>(req.ChannelType, ignoreCase: true, out var channelType))
            {
                return Results.Problem(title: "Invalid channel type", detail: $"Unknown alert channel type '{req.ChannelType}'.", statusCode: StatusCodes.Status400BadRequest);
            }

            var rule = new AlertRule
            {
                Id = Guid.NewGuid(),
                Name = req.Name.Trim(),
                WorkflowId = req.WorkflowId,
                EventType = eventType.ToString(),
                ChannelType = channelType.ToString(),
                TargetConfigJson = string.IsNullOrWhiteSpace(req.TargetConfigJson) ? "{}" : req.TargetConfigJson,
                IsEnabled = req.IsEnabled ?? true,
                CreatedAtUtc = DateTime.UtcNow
            };

            db.AlertRules.Add(rule);
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(Actor(user), "AlertRuleCreated", "AlertRule", rule.Id.ToString(), new { rule.Name, rule.EventType, rule.ChannelType }, ct: ct);
            return Results.Created($"/api/alert-rules/{rule.Id}", rule);
        })
        .RequireAuthorization("Admin")
        .WithTags("Alerts");

        api.MapDelete("/alert-rules/{id:guid}", async (Guid id, SchedulerDbContext db, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var rule = await db.AlertRules.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (rule is null) return Results.NotFound();

            db.AlertRules.Remove(rule);
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(Actor(user), "AlertRuleDeleted", "AlertRule", id.ToString(), ct: ct);
            return Results.NoContent();
        })
        .RequireAuthorization("Admin")
        .WithTags("Alerts");
    }

    private static string Actor(ClaimsPrincipal principal) =>
        principal.FindFirstValue("unique_name") ?? principal.Identity?.Name ?? "api";
}

public sealed record OverrideStepStatusRequest(string Status, string? Reason = null);
public sealed record CreateAlertRuleRequest(string Name, Guid? WorkflowId, string EventType, string ChannelType, string? TargetConfigJson = "{}", bool? IsEnabled = true);
