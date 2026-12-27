using System.Text.Json;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using Scheduler.Agent.Options;
using Scheduler.Agent.Storage;
using Scheduler.Shared.Messaging;

namespace Scheduler.Agent.Services;

public sealed class NatsAgentWorker(
    AgentLocalStore store,
    AgentCapabilityDetector capabilityDetector,
    IManagerApiClient managerApi,
    StepExecutionCoordinator coordinator,
    IOptions<AgentOptions> options,
    ILogger<NatsAgentWorker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private volatile bool _registered;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        if (opts.AgentId == Guid.Empty)
        {
            opts.AgentId = Guid.NewGuid();
        }

        await store.InitializeAsync(stoppingToken);

        var capabilities = await capabilityDetector.DetectAsync(stoppingToken);
        var registration = new AgentRegistrationRequest(opts.AgentId, opts.Name, Environment.MachineName, opts.IsCoLocated, opts.Queues, capabilities);
        _registered = await managerApi.RegisterAgentAsync(registration, stoppingToken);

        var heartbeatTask = RunHeartbeatLoopAsync(opts, registration, stoppingToken);

        try
        {
            await using var nats = new NatsConnection(new NatsOpts { Url = opts.NatsUrl });
            await nats.ConnectAsync();
            logger.LogInformation("Agent {AgentName} ({AgentId}) connected to NATS at {NatsUrl}.", opts.Name, opts.AgentId, opts.NatsUrl);

            var subjects = new List<string> { NatsSubjects.StepDispatchByAgent(opts.AgentId) };
            foreach (var q in opts.Queues.Where(q => !string.IsNullOrWhiteSpace(q)))
            {
                subjects.Add(NatsSubjects.StepDispatchByQueue(q));
            }

            if (opts.IsCoLocated)
            {
                subjects.Add(NatsSubjects.StepDispatchCoLocated);
            }

            var subTasks = subjects.Select(subject => ConsumeDispatchSubjectAsync(nats, subject, stoppingToken)).ToList();
            subTasks.Add(ConsumeCancelSubjectAsync(nats, NatsSubjects.StepCancelByAgent(opts.AgentId), stoppingToken));
            await Task.WhenAll(subTasks);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Clean shutdown
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "NATS worker loop stopped for agent {AgentId}; local outbox replay remains active.", opts.AgentId);
        }

        await heartbeatTask;
    }

    private async Task ConsumeDispatchSubjectAsync(NatsConnection nats, string subject, CancellationToken ct)
    {
        await foreach (var msg in nats.SubscribeAsync<string>(subject, cancellationToken: ct))
        {
            if (string.IsNullOrWhiteSpace(msg.Data))
            {
                continue;
            }

            try
            {
                var dispatch = JsonSerializer.Deserialize<StepDispatchMessage>(msg.Data, JsonOptions);
                if (dispatch is not null)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await coordinator.ExecuteAsync(dispatch, ct);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Background step execution failed for {StepKey} ({StepRunId}).", dispatch.StepKey, dispatch.StepRunId);
                        }
                    }, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to deserialize dispatched message on subject {Subject}.", subject);
            }
        }
    }

    private async Task ConsumeCancelSubjectAsync(NatsConnection nats, string subject, CancellationToken ct)
    {
        await foreach (var msg in nats.SubscribeAsync<string>(subject, cancellationToken: ct))
        {
            if (string.IsNullOrWhiteSpace(msg.Data))
            {
                continue;
            }

            try
            {
                var cancel = JsonSerializer.Deserialize<StepCancelMessage>(msg.Data, JsonOptions);
                if (cancel is not null)
                {
                    coordinator.TryCancelStep(cancel.StepRunId);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to process cancel message on subject {Subject}.", subject);
            }
        }
    }

    private async Task RunHeartbeatLoopAsync(AgentOptions opts, AgentRegistrationRequest registration, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, opts.HeartbeatIntervalSeconds));
        while (!ct.IsCancellationRequested)
        {
            if (!_registered)
            {
                _registered = await managerApi.RegisterAgentAsync(registration, ct);
            }
            else
            {
                var ok = await managerApi.SendHeartbeatAsync(
                    new AgentHeartbeatMessage(opts.AgentId, "Online", DateTime.UtcNow, coordinator.ActiveStepCount),
                    ct);
                if (!ok)
                {
                    _registered = await managerApi.RegisterAgentAsync(registration, ct);
                }
            }

            try
            {
                await Task.Delay(_registered ? interval : TimeSpan.FromSeconds(3), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
