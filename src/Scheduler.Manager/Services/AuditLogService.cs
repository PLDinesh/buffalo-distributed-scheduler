using System.Text.Json;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;

namespace Scheduler.Manager.Services;

public sealed class AuditLogService(SchedulerDbContext db)
{
    public async Task RecordAsync(
        string actor,
        string action,
        string entityType,
        string entityId,
        object? details = null,
        string? traceId = null,
        CancellationToken ct = default)
    {
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TimestampUtc = DateTime.UtcNow,
            Actor = actor,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            DetailsJson = details is null ? "{}" : JsonSerializer.Serialize(details),
            TraceId = traceId ?? string.Empty
        });
        await db.SaveChangesAsync(ct);
    }
}
