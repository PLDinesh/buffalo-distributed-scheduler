using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Scheduling;
using Scheduler.Manager.Services;
using Scheduler.Shared.Calendars;

namespace Scheduler.Manager.Endpoints;

public static class ScaleOpsEndpoints
{
    public static void MapScaleOpsEndpoints(this RouteGroupBuilder api)
    {
        // --- Execution Queues ---
        api.MapGet("/queues", async (SchedulerDbContext db, CancellationToken ct) =>
        {
            var queues = await db.ExecutionQueues.AsNoTracking().OrderBy(q => q.Name).ToListAsync(ct);
            var activeCounts = await db.StepRuns.AsNoTracking()
                .Where(s => s.AssignedQueue != null && (s.Status == "Queued" || s.Status == "Running"))
                .GroupBy(s => s.AssignedQueue!)
                .Select(g => new { Queue = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Queue, x => x.Count, StringComparer.OrdinalIgnoreCase, ct);

            var waitingCounts = await db.StepRuns.AsNoTracking()
                .Where(s => s.AssignedQueue != null && s.Status == "WaitingResource")
                .GroupBy(s => s.AssignedQueue!)
                .Select(g => new { Queue = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Queue, x => x.Count, StringComparer.OrdinalIgnoreCase, ct);

            return Results.Ok(queues.Select(q => new
            {
                q.Id,
                q.Name,
                q.Description,
                q.State,
                q.MaxConcurrency,
                q.DispatchStrategy,
                ActiveSteps = activeCounts.GetValueOrDefault(q.Name, 0),
                WaitingSteps = waitingCounts.GetValueOrDefault(q.Name, 0),
                q.CreatedAtUtc
            }));
        })
        .RequireAuthorization("Authenticated")
        .WithTags("Queues");

        api.MapPost("/queues", async ([FromBody] UpsertQueueRequest req, SchedulerDbContext db, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.Problem(title: "Invalid queue name", detail: "Name is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (await db.ExecutionQueues.AnyAsync(q => q.Name == req.Name.Trim(), ct))
            {
                return Results.Problem(title: "Queue exists", detail: $"Queue '{req.Name}' already exists.", statusCode: StatusCodes.Status409Conflict);
            }

            var queue = new ExecutionQueue
            {
                Id = Guid.NewGuid(),
                Name = req.Name.Trim(),
                Description = req.Description ?? string.Empty,
                State = string.IsNullOrWhiteSpace(req.State) ? "Active" : req.State,
                MaxConcurrency = Math.Max(1, req.MaxConcurrency ?? 10),
                DispatchStrategy = string.IsNullOrWhiteSpace(req.DispatchStrategy) ? "RoundRobin" : req.DispatchStrategy,
                CreatedAtUtc = DateTime.UtcNow
            };
            db.ExecutionQueues.Add(queue);
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(Actor(user), "QueueCreated", "ExecutionQueue", queue.Id.ToString(), new { queue.Name, queue.MaxConcurrency }, ct: ct);
            return Results.Created($"/api/queues/{queue.Id}", queue);
        })
        .RequireAuthorization("Admin")
        .WithTags("Queues");

        api.MapPut("/queues/{id:guid}", async (Guid id, [FromBody] UpsertQueueRequest req, SchedulerDbContext db, WorkflowOrchestrator orchestrator, CancellationToken ct) =>
        {
            var queue = await db.ExecutionQueues.FirstOrDefaultAsync(q => q.Id == id, ct);
            if (queue is null) return Results.NotFound();

            queue.Description = req.Description ?? queue.Description;
            if (!string.IsNullOrWhiteSpace(req.State)) queue.State = req.State;
            if (req.MaxConcurrency.HasValue) queue.MaxConcurrency = Math.Max(1, req.MaxConcurrency.Value);
            if (!string.IsNullOrWhiteSpace(req.DispatchStrategy)) queue.DispatchStrategy = req.DispatchStrategy;

            await db.SaveChangesAsync(ct);
            if (string.Equals(queue.State, "Active", StringComparison.OrdinalIgnoreCase))
            {
                await orchestrator.DispatchWaitingStepsAsync(ct);
            }

            return Results.Ok(queue);
        })
        .RequireAuthorization("Admin")
        .WithTags("Queues");

        api.MapPost("/queues/{id:guid}/state", async (Guid id, [FromBody] QueueStateRequest req, SchedulerDbContext db, WorkflowOrchestrator orchestrator, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (req.State is not ("Active" or "Paused" or "Closed"))
            {
                return Results.Problem(title: "Invalid state", detail: "State must be Active, Paused, or Closed.", statusCode: StatusCodes.Status400BadRequest);
            }

            var queue = await db.ExecutionQueues.FirstOrDefaultAsync(q => q.Id == id, ct);
            if (queue is null) return Results.NotFound();

            queue.State = req.State;
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(Actor(user), "QueueStateChanged", "ExecutionQueue", queue.Id.ToString(), new { queue.Name, queue.State }, ct: ct);

            if (queue.State == "Active")
            {
                await orchestrator.DispatchWaitingStepsAsync(ct);
            }

            return Results.Ok(queue);
        })
        .RequireAuthorization("Operator")
        .WithTags("Queues");

        api.MapDelete("/queues/{id:guid}", async (Guid id, SchedulerDbContext db, CancellationToken ct) =>
        {
            var queue = await db.ExecutionQueues.FirstOrDefaultAsync(q => q.Id == id, ct);
            if (queue is null) return Results.NotFound();
            db.ExecutionQueues.Remove(queue);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
        .RequireAuthorization("Admin")
        .WithTags("Queues");

        // --- Resource Locks ---
        api.MapGet("/resources", async (SchedulerDbContext db, CancellationToken ct) =>
        {
            var locks = await db.ResourceLocks.AsNoTracking().OrderBy(r => r.Name).ToListAsync(ct);
            var allocated = await db.ResourceAllocations.AsNoTracking()
                .GroupBy(a => a.ResourceLockId)
                .Select(g => new { LockId = g.Key, Units = g.Sum(x => x.Units) })
                .ToDictionaryAsync(x => x.LockId, x => x.Units, ct);

            return Results.Ok(locks.Select(l => new
            {
                l.Id,
                l.Name,
                l.Description,
                l.TotalUnits,
                AllocatedUnits = allocated.GetValueOrDefault(l.Id, 0),
                l.CreatedAtUtc
            }));
        })
        .RequireAuthorization("Authenticated")
        .WithTags("Resources");

        api.MapPost("/resources", async ([FromBody] UpsertResourceRequest req, SchedulerDbContext db, AuditLogService audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.Problem(title: "Invalid name", detail: "Resource name is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (await db.ResourceLocks.AnyAsync(r => r.Name == req.Name.Trim(), ct))
            {
                return Results.Problem(title: "Resource exists", detail: $"Resource '{req.Name}' already exists.", statusCode: StatusCodes.Status409Conflict);
            }

            var res = new ResourceLock
            {
                Id = Guid.NewGuid(),
                Name = req.Name.Trim(),
                Description = req.Description ?? string.Empty,
                TotalUnits = Math.Max(1, req.TotalUnits ?? 1),
                CreatedAtUtc = DateTime.UtcNow
            };
            db.ResourceLocks.Add(res);
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(Actor(user), "ResourceCreated", "ResourceLock", res.Id.ToString(), new { res.Name, res.TotalUnits }, ct: ct);
            return Results.Created($"/api/resources/{res.Id}", res);
        })
        .RequireAuthorization("Admin")
        .WithTags("Resources");

        api.MapPut("/resources/{id:guid}", async (Guid id, [FromBody] UpsertResourceRequest req, SchedulerDbContext db, WorkflowOrchestrator orchestrator, CancellationToken ct) =>
        {
            var res = await db.ResourceLocks.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (res is null) return Results.NotFound();

            res.Description = req.Description ?? res.Description;
            if (req.TotalUnits.HasValue) res.TotalUnits = Math.Max(1, req.TotalUnits.Value);
            await db.SaveChangesAsync(ct);
            await orchestrator.DispatchWaitingStepsAsync(ct);
            return Results.Ok(res);
        })
        .RequireAuthorization("Admin")
        .WithTags("Resources");

        api.MapDelete("/resources/{id:guid}", async (Guid id, SchedulerDbContext db, CancellationToken ct) =>
        {
            var res = await db.ResourceLocks.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (res is null) return Results.NotFound();
            db.ResourceLocks.Remove(res);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
        .RequireAuthorization("Admin")
        .WithTags("Resources");

        // --- Schedule Forecast ---
        api.MapGet("/schedules/forecast", async ([FromQuery] int? hours, SchedulerDbContext db, CancellationToken ct) =>
        {
            var windowHours = Math.Clamp(hours ?? 24, 1, 720);
            var now = DateTime.UtcNow;
            var horizon = now.AddHours(windowHours);

            var schedules = await db.WorkflowSchedules.AsNoTracking()
                .Include(s => s.Workflow)
                .Where(s => s.IsEnabled && !s.Workflow.IsArchived && !s.Workflow.IsHeld &&
                            (s.TriggerType == "Cron" || s.TriggerType == "BusinessCalendar"))
                .ToListAsync(ct);

            var calendars = await db.Calendars.AsNoTracking().Include(c => c.Holidays).ToListAsync(ct);
            var registry = new CalendarRegistry(
                calendars.Select(c => new BusinessCalendar(c.Code, c.Name, c.Holidays.Select(h => h.HolidayDate))),
                calendars.FirstOrDefault()?.Code);

            var forecast = new List<ForecastEntry>();
            foreach (var schedule in schedules)
            {
                var cursor = now;
                for (var i = 0; i < 100 && forecast.Count < 500; i++)
                {
                    var next = SchedulerBackgroundService.ComputeNextRun(schedule.TriggerType, schedule.ConfigJson, registry, cursor);
                    if (next is null || next > horizon)
                    {
                        break;
                    }

                    forecast.Add(new ForecastEntry(
                        schedule.Id,
                        schedule.Name,
                        schedule.WorkflowId,
                        schedule.Workflow.Key,
                        schedule.Workflow.Name,
                        schedule.TriggerType,
                        next.Value));
                    cursor = next.Value.AddSeconds(1);
                }
            }

            return Results.Ok(forecast.OrderBy(x => x.NextRunUtc).ToList());
        })
        .RequireAuthorization("Authenticated")
        .WithTags("Schedules");
    }

    private static string Actor(ClaimsPrincipal principal) =>
        principal.FindFirstValue("unique_name") ?? principal.Identity?.Name ?? "api";
}

public sealed record ForecastEntry(Guid ScheduleId, string ScheduleName, Guid WorkflowId, string WorkflowKey, string WorkflowName, string TriggerType, DateTime NextRunUtc);
public sealed record UpsertQueueRequest(string Name, string? Description = null, string? State = "Active", int? MaxConcurrency = 10, string? DispatchStrategy = "RoundRobin");
public sealed record QueueStateRequest(string State);
public sealed record UpsertResourceRequest(string Name, string? Description = null, int? TotalUnits = 1);
