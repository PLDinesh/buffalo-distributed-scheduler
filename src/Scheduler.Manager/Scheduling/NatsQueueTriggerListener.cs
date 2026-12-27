using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using Scheduler.Manager.Data;
using Scheduler.Manager.Options;
using Scheduler.Manager.Services;

namespace Scheduler.Manager.Scheduling;

public sealed class NatsQueueTriggerListener(
    IServiceScopeFactory scopeFactory,
    IOptions<SchedulerManagerOptions> options,
    ILogger<NatsQueueTriggerListener> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var nats = new NatsConnection(new NatsOpts { Url = options.Value.Nats.Url });
            await nats.ConnectAsync();
            logger.LogInformation("NATS Queue Trigger Listener connected to {Url}.", options.Value.Nats.Url);

            await foreach (var msg in nats.SubscribeAsync<string>("scheduler.triggers.>", cancellationToken: stoppingToken))
            {
                if (string.IsNullOrWhiteSpace(msg.Data))
                {
                    continue;
                }

                await HandleInboundTriggerAsync(msg.Subject, msg.Data, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "NATS Queue Trigger Listener stopped (broker may be offline).");
        }
    }

    private async Task HandleInboundTriggerAsync(string subject, string jsonPayload, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SchedulerDbContext>();
        var orchestrator = scope.ServiceProvider.GetRequiredService<WorkflowOrchestrator>();

        var schedules = await db.WorkflowSchedules
            .Where(s => s.IsEnabled && s.TriggerType == "NatsQueue")
            .ToListAsync(ct);

        var payloadVars = ParsePayload(jsonPayload);

        foreach (var schedule in schedules)
        {
            string? configuredSubject = null;
            try
            {
                using var doc = JsonDocument.Parse(schedule.ConfigJson);
                if (doc.RootElement.TryGetProperty("subject", out var sp))
                {
                    configuredSubject = sp.GetString();
                }
            }
            catch
            {
                continue;
            }

            if (!string.Equals(configuredSubject, subject, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var decision = await OverlapPolicyEvaluator.EvaluateAsync(db, schedule.WorkflowId, schedule.OverlapPolicy, ct);
            if (!decision.ShouldStart)
            {
                logger.LogInformation("NATS trigger for schedule {Name} skipped: {Reason}", schedule.Name, decision.Reason);
                continue;
            }

            await orchestrator.StartRunAsync(schedule.WorkflowId, "NatsQueue", $"nats:{subject}", payloadVars, null, ct: ct);
            schedule.LastRunUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
    }

    private static Dictionary<string, string> ParsePayload(string jsonPayload)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.ToString();
                }
            }
        }
        catch
        {
            dict["raw_payload"] = jsonPayload;
        }

        return dict;
    }
}
