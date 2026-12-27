using System.Text.Json;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using Scheduler.Manager.Options;
using Scheduler.Shared.Messaging;

namespace Scheduler.Manager.Services;

public interface IStepDispatcher
{
    Task DispatchAsync(StepDispatchMessage message, CancellationToken ct = default);
    Task CancelAsync(Guid agentId, StepCancelMessage message, CancellationToken ct = default) => Task.CompletedTask;
}

public sealed class NatsStepDispatcher(
    IOptions<SchedulerManagerOptions> options,
    ILogger<NatsStepDispatcher> logger) : IStepDispatcher
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task DispatchAsync(StepDispatchMessage message, CancellationToken ct = default)
    {
        var subject = ResolveSubject(message);
        var payload = JsonSerializer.Serialize(message, JsonOptions);

        try
        {
            await using var nats = new NatsConnection(new NatsOpts { Url = options.Value.Nats.Url });
            await nats.ConnectAsync();
            await nats.PublishAsync(subject, payload, cancellationToken: ct);
            logger.LogInformation("Dispatched step {StepKey} (run {RunId}) to NATS subject {Subject}.", message.StepKey, message.RunId, subject);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not publish step {StepKey} (run {RunId}) to NATS subject {Subject}.", message.StepKey, message.RunId, subject);
        }
    }

    public async Task CancelAsync(Guid agentId, StepCancelMessage message, CancellationToken ct = default)
    {
        var subject = NatsSubjects.StepCancelByAgent(agentId);
        var payload = JsonSerializer.Serialize(message, JsonOptions);

        try
        {
            await using var nats = new NatsConnection(new NatsOpts { Url = options.Value.Nats.Url });
            await nats.ConnectAsync();
            await nats.PublishAsync(subject, payload, cancellationToken: ct);
            logger.LogInformation("Published cancel for step run {StepRunId} to agent {AgentId}.", message.StepRunId, agentId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not publish cancel for step run {StepRunId} to subject {Subject}.", message.StepRunId, subject);
        }
    }

    public static string ResolveSubject(StepDispatchMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.TargetAgentId) && Guid.TryParse(message.TargetAgentId, out var agentId))
        {
            return NatsSubjects.StepDispatchByAgent(agentId);
        }

        if (!string.IsNullOrWhiteSpace(message.TargetQueue))
        {
            return NatsSubjects.StepDispatchByQueue(message.TargetQueue);
        }

        return NatsSubjects.StepDispatchCoLocated;
    }
}
