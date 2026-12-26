using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Scheduler.Manager.Data;
using Scheduler.Manager.Services;
using Scheduler.Shared.Calendars;

namespace Scheduler.Manager.Scheduling;

public sealed class SchedulerBackgroundService(
    IServiceScopeFactory scopeFactory,
    ILogger<SchedulerBackgroundService> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await EvaluateDueSchedulesAsync(DateTime.UtcNow, stoppingToken);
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
