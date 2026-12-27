using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Options;
using Scheduler.Manager.Scheduling;
using Scheduler.Manager.Services;
using Scheduler.Shared.Messaging;
using Scheduler.Shared.Models;
using Xunit;

namespace Scheduler.Manager.Tests;

public sealed class MilestoneATests
{
    private static SchedulerDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<SchedulerDbContext>()
            .UseInMemoryDatabase($"milestone-a-{Guid.NewGuid():N}")
            .Options);

    private static (Workflow wf, WorkflowStep s1, WorkflowStep s2) SeedTwoStepWorkflow(
        SchedulerDbContext db,
        string onFailure = "abort",
        string retryJson = "{}",
        bool softDisableFirst = false)
    {
        var wf = new Workflow
        {
            Id = Guid.NewGuid(),
            Key = $"wf-{Guid.NewGuid():N}"[..16],
            Name = "Test Workflow",
            Version = 1,
            IsActive = true,
            SlaMaxDurationMinutes = 10,
            SlaWarningPercent = 50,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
        var s1 = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowId = wf.Id,
            StepKey = "step_1",
            Name = "Step 1",
            StepType = "echo",
            OnFailure = onFailure,
            RetryPolicyJson = retryJson,
            IsSoftDisabled = softDisableFirst,
            JoinCondition = "all_succeeded"
        };
        var s2 = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowId = wf.Id,
            StepKey = "step_2",
            Name = "Step 2",
            StepType = "echo",
            JoinCondition = "all_succeeded"
        };
        db.Workflows.Add(wf);
        db.WorkflowSteps.AddRange(s1, s2);
        db.StepDependencies.Add(new StepDependency
        {
            Id = Guid.NewGuid(),
            WorkflowId = wf.Id,
            StepId = s2.Id,
            DependsOnStepId = s1.Id,
            Condition = "on_success"
        });
        db.SaveChanges();
        return (wf, s1, s2);
    }

    [Fact]
    public async Task RetryPolicy_RetriesFailedStep_AndSucceedsOnSecondAttempt()
    {
        await using var db = CreateDb();
        var (wf, _, _) = SeedTwoStepWorkflow(db, onFailure: "abort", retryJson: """{"maxAttempts":2,"delaySeconds":10,"backoffMultiplier":2.0}""");
        var dispatcher = new FakeDispatcher();
        var orchestrator = new WorkflowOrchestrator(db, dispatcher, NullLogger<WorkflowOrchestrator>.Instance);

        var run = await orchestrator.StartRunAsync(wf.Id, "Manual", "tester");
        Assert.Equal("OnTrack", run.SlaStatus);
        var attempt1 = run.StepRuns.First(s => s.StepKey == "step_1" && s.Attempt == 1);

        var failRes = await orchestrator.ProcessReceiptAsync(MakeReceipt(run.Id, attempt1.Id, "step_1", 1, StepRunStatus.Failed, "boom"));
        Assert.Equal("Running", failRes.WorkflowStatus);

        var attempt2 = await db.StepRuns.FirstAsync(s => s.WorkflowRunId == run.Id && s.StepKey == "step_1" && s.Attempt == 2);
        Assert.Equal(nameof(StepRunStatus.WaitingRetry), attempt2.Status);
        Assert.NotNull(attempt2.NextRetryAtUtc);

        var dispatched = await orchestrator.DispatchDueRetriesAsync(DateTime.UtcNow.AddSeconds(30));
        Assert.Equal(1, dispatched);

        var okRes = await orchestrator.ProcessReceiptAsync(MakeReceipt(run.Id, attempt2.Id, "step_1", 2, StepRunStatus.Succeeded));
        Assert.Contains("step_2", okRes.DispatchedSteps);
    }

    [Fact]
    public async Task OnFailureAbort_CancelsRemainingSteps_AndMarksRunFailed()
    {
        await using var db = CreateDb();
        var (wf, _, _) = SeedTwoStepWorkflow(db, onFailure: "abort");
        var dispatcher = new FakeDispatcher();
        var orchestrator = new WorkflowOrchestrator(db, dispatcher, NullLogger<WorkflowOrchestrator>.Instance);

        var run = await orchestrator.StartRunAsync(wf.Id, "Manual", "tester");
        var s1 = run.StepRuns.First(s => s.StepKey == "step_1");

        var res = await orchestrator.ProcessReceiptAsync(MakeReceipt(run.Id, s1.Id, "step_1", 1, StepRunStatus.Failed, "fatal"));
        Assert.Equal("Failed", res.WorkflowStatus);
        var s2 = await db.StepRuns.FirstAsync(s => s.WorkflowRunId == run.Id && s.StepKey == "step_2");
        Assert.Equal(nameof(StepRunStatus.Cancelled), s2.Status);
    }

    [Fact]
    public async Task OnFailureContinueOnError_AllowsWorkflowToSucceed()
    {
        await using var db = CreateDb();
        var wf = new Workflow
        {
            Id = Guid.NewGuid(),
            Key = "continue-wf",
            Name = "Continue",
            Version = 1,
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
        var s1 = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepKey = "s1", Name = "S1", OnFailure = "continue_on_error" };
        db.Workflows.Add(wf);
        db.WorkflowSteps.Add(s1);
        await db.SaveChangesAsync();

        var orchestrator = new WorkflowOrchestrator(db, new FakeDispatcher(), NullLogger<WorkflowOrchestrator>.Instance);
        var run = await orchestrator.StartRunAsync(wf.Id, "Manual", "tester");
        var sr1 = run.StepRuns.First();
        var res = await orchestrator.ProcessReceiptAsync(MakeReceipt(run.Id, sr1.Id, "s1", 1, StepRunStatus.Failed, "non-fatal"));
        Assert.Equal("Succeeded", res.WorkflowStatus);
    }

    [Fact]
    public async Task SoftDisabledStep_SkipsExecutionAndAdvancesDownstream()
    {
        await using var db = CreateDb();
        var (wf, _, _) = SeedTwoStepWorkflow(db, softDisableFirst: true);
        var dispatcher = new FakeDispatcher();
        var orchestrator = new WorkflowOrchestrator(db, dispatcher, NullLogger<WorkflowOrchestrator>.Instance);

        var run = await orchestrator.StartRunAsync(wf.Id, "Manual", "tester");
        var s1 = run.StepRuns.First(s => s.StepKey == "step_1");
        Assert.Equal(nameof(StepRunStatus.Succeeded), s1.Status);
        Assert.Contains("step_2", dispatcher.Dispatched.Select(d => d.StepKey));
        Assert.DoesNotContain("step_1", dispatcher.Dispatched.Select(d => d.StepKey));
    }

    [Fact]
    public async Task CancelRun_And_OverrideStepStatus_WorkAsExpected()
    {
        await using var db = CreateDb();
        var (wf, _, _) = SeedTwoStepWorkflow(db);
        var dispatcher = new FakeDispatcher();
        var orchestrator = new WorkflowOrchestrator(db, dispatcher, NullLogger<WorkflowOrchestrator>.Instance);

        var run = await orchestrator.StartRunAsync(wf.Id, "Manual", "tester");
        var s1 = run.StepRuns.First(s => s.StepKey == "step_1");
        s1.Status = nameof(StepRunStatus.Running);
        s1.AgentId = Guid.NewGuid();
        await db.SaveChangesAsync();

        var cancelled = await orchestrator.CancelRunAsync(run.Id, "ops-user");
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.Single(dispatcher.Cancelled);

        // Retry step 1 and override to Succeeded -> dispatches step 2
        await orchestrator.RetryStepAsync(run.Id, s1.Id, "ops-user");
        var latestS1 = await db.StepRuns.Where(s => s.WorkflowRunId == run.Id && s.StepKey == "step_1").OrderByDescending(s => s.Attempt).FirstAsync();
        await orchestrator.OverrideStepStatusAsync(run.Id, latestS1.Id, StepRunStatus.Succeeded, "ops-user", "bypass");
        var refreshedRun = await db.WorkflowRuns.Include(r => r.StepRuns).FirstAsync(r => r.Id == run.Id);
        Assert.Equal("Running", refreshedRun.Status);
        var latestS2 = refreshedRun.StepRuns.Where(s => s.StepKey == "step_2").OrderByDescending(s => s.Attempt).First();
        Assert.Equal(nameof(StepRunStatus.Queued), latestS2.Status);
    }

    [Fact]
    public async Task SlaEvaluator_And_OrphanSweeper_TransitionAndRaiseAlerts()
    {
        var dbName = $"milestone-a-bg-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddDbContext<SchedulerDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddSingleton<IStepDispatcher, FakeDispatcher>();
        services.AddSingleton<IHttpClientFactory, FakeHttpClientFactory>();
        services.AddOptions<SchedulerManagerOptions>();
        services.AddScoped<AlertService>();
        services.AddScoped<WorkflowOrchestrator>();
        services.AddLogging();
        using var sp = services.BuildServiceProvider();

        var start = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        Guid agentId;
        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SchedulerDbContext>();
            var (wf, s1, _) = SeedTwoStepWorkflow(db, onFailure: "abort");
            agentId = Guid.NewGuid();
            db.Agents.Add(new Agent
            {
                Id = agentId,
                Name = "worker-1",
                Status = "Online",
                LastHeartbeatUtc = start.AddMinutes(-5),
                RegisteredAtUtc = start.AddHours(-1)
            });
            var run = new WorkflowRun
            {
                Id = Guid.NewGuid(),
                WorkflowId = wf.Id,
                WorkflowVersion = 1,
                Status = "Running",
                SlaStatus = "OnTrack",
                StartedAtUtc = start,
                QueuedAtUtc = start,
                SlaDeadlineUtc = start.AddMinutes(10)
            };
            run.StepRuns.Add(new StepRun
            {
                Id = Guid.NewGuid(),
                WorkflowRunId = run.Id,
                StepId = s1.Id,
                StepKey = s1.StepKey,
                Attempt = 1,
                AgentId = agentId,
                Status = nameof(StepRunStatus.Running),
                StartedAtUtc = start
            });
            db.WorkflowRuns.Add(run);
            await db.SaveChangesAsync();
        }

        var bg = new SchedulerBackgroundService(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<SchedulerBackgroundService>.Instance);

        var warnTransitions = await bg.EvaluateSlaAsync(start.AddMinutes(6));
        Assert.Equal(1, warnTransitions);
        var breachTransitions = await bg.EvaluateSlaAsync(start.AddMinutes(11));
        Assert.Equal(1, breachTransitions);

        var swept = await bg.SweepOrphanedStepsAndAgentsAsync(start.AddMinutes(12));
        Assert.Equal(1, swept);

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SchedulerDbContext>();
            var alerts = await db.AlertInstances.ToListAsync();
            Assert.Contains(alerts, a => a.EventType == nameof(AlertEventType.SlaWarning));
            Assert.Contains(alerts, a => a.EventType == nameof(AlertEventType.SlaBreached));
            Assert.Contains(alerts, a => a.EventType == nameof(AlertEventType.AgentOffline));
            var agent = await db.Agents.FirstAsync(a => a.Id == agentId);
            Assert.Equal("Offline", agent.Status);
        }
    }

    [Fact]
    public async Task SchemaUpgradeGuard_NoOpsOnInMemory_AndContainsLiteralJsonDefaults()
    {
        await using var db = CreateDb();
        await SchemaUpgradeGuard.EnsureSchemaAsync(db);
        Assert.Contains("DEFAULT '{}'", SchemaUpgradeGuard.UpgradeDdl, StringComparison.Ordinal);
    }

    private static StepReceiptMessage MakeReceipt(Guid runId, Guid stepRunId, string stepKey, int attempt, StepRunStatus status, string? error = null) =>
        new($"{stepRunId:N}:{attempt}:test", runId, stepRunId, stepKey, Guid.NewGuid(), attempt, status, status == StepRunStatus.Succeeded ? 0 : 1, error, null, DateTime.UtcNow, DateTime.UtcNow);

    private sealed class FakeDispatcher : IStepDispatcher
    {
        public List<StepDispatchMessage> Dispatched { get; } = [];
        public List<StepCancelMessage> Cancelled { get; } = [];
        public Task DispatchAsync(StepDispatchMessage message, CancellationToken ct = default)
        {
            Dispatched.Add(message);
            return Task.CompletedTask;
        }
        public Task CancelAsync(Guid agentId, StepCancelMessage message, CancellationToken ct = default)
        {
            Cancelled.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
