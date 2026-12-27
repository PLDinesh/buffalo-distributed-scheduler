using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Services;
using Scheduler.Shared.Messaging;
using Scheduler.Shared.Models;
using Xunit;

namespace Scheduler.Manager.Tests;

public sealed class MilestoneBTests
{
    private static SchedulerDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<SchedulerDbContext>()
            .UseInMemoryDatabase($"milestone-b-{Guid.NewGuid():N}")
            .Options);

    [Fact]
    public async Task ResourceLock_HoldsSecondStepUntilFirstReleases()
    {
        await using var db = CreateDb();
        db.ResourceLocks.Add(new ResourceLock
        {
            Id = Guid.NewGuid(),
            Name = "erp_db",
            TotalUnits = 1,
            CreatedAtUtc = DateTime.UtcNow
        });

        var wf = new Workflow { Id = Guid.NewGuid(), Key = "lock-wf", Name = "Lock WF", Version = 1, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow };
        var s1 = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepKey = "a", Name = "A", RequiredResourcesJson = """{"erp_db":1}""", Priority = 90 };
        var s2 = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepKey = "b", Name = "B", RequiredResourcesJson = """{"erp_db":1}""", Priority = 50 };
        db.Workflows.Add(wf);
        db.WorkflowSteps.AddRange(s1, s2);
        await db.SaveChangesAsync();

        var dispatcher = new RecordingDispatcher();
        var orch = new WorkflowOrchestrator(db, dispatcher, NullLogger<WorkflowOrchestrator>.Instance);

        var run = await orch.StartRunAsync(wf.Id, "Manual", "tester");
        Assert.Single(dispatcher.Dispatched);
        Assert.Equal("a", dispatcher.Dispatched[0].StepKey);

        var srB = await db.StepRuns.FirstAsync(s => s.WorkflowRunId == run.Id && s.StepKey == "b");
        Assert.Equal(nameof(StepRunStatus.WaitingResource), srB.Status);

        var srA = await db.StepRuns.FirstAsync(s => s.WorkflowRunId == run.Id && s.StepKey == "a");
        await orch.ProcessReceiptAsync(new StepReceiptMessage("done-a", run.Id, srA.Id, "a", Guid.NewGuid(), 1, StepRunStatus.Succeeded, 0, null, null, DateTime.UtcNow, DateTime.UtcNow));

        Assert.Equal(2, dispatcher.Dispatched.Count);
        Assert.Equal("b", dispatcher.Dispatched[1].StepKey);
    }

    [Fact]
    public async Task ExecutionQueue_PausedAndClosedAndConcurrency_AreEnforced()
    {
        await using var db = CreateDb();
        db.ExecutionQueues.Add(new ExecutionQueue { Id = Guid.NewGuid(), Name = "closed_q", State = "Closed", MaxConcurrency = 5, CreatedAtUtc = DateTime.UtcNow });
        db.ExecutionQueues.Add(new ExecutionQueue { Id = Guid.NewGuid(), Name = "paused_q", State = "Paused", MaxConcurrency = 5, CreatedAtUtc = DateTime.UtcNow });

        var wf = new Workflow { Id = Guid.NewGuid(), Key = "q-wf", Name = "Queue WF", Version = 1, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow };
        var sClosed = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepKey = "c", Name = "Closed", OnFailure = "continue_on_error", TargetSelectorJson = """{"queue_name":"closed_q"}""" };
        var sPaused = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepKey = "p", Name = "Paused", TargetSelectorJson = """{"queue_name":"paused_q"}""" };
        db.Workflows.Add(wf);
        db.WorkflowSteps.AddRange(sClosed, sPaused);
        await db.SaveChangesAsync();

        var dispatcher = new RecordingDispatcher();
        var orch = new WorkflowOrchestrator(db, dispatcher, NullLogger<WorkflowOrchestrator>.Instance);

        var run = await orch.StartRunAsync(wf.Id, "Manual", "tester");
        Assert.Empty(dispatcher.Dispatched);

        var srClosed = await db.StepRuns.FirstAsync(s => s.WorkflowRunId == run.Id && s.StepKey == "c");
        var srPaused = await db.StepRuns.FirstAsync(s => s.WorkflowRunId == run.Id && s.StepKey == "p");
        Assert.Equal(nameof(StepRunStatus.Failed), srClosed.Status);
        Assert.Equal(nameof(StepRunStatus.WaitingResource), srPaused.Status);
    }

    [Fact]
    public async Task PreconditionExpression_SkipsStepWhenFalse()
    {
        await using var db = CreateDb();
        var wf = new Workflow
        {
            Id = Guid.NewGuid(),
            Key = "cond-wf",
            Name = "Cond WF",
            Version = 1,
            IsActive = true,
            VariablesJson = """[{"name":"env","type":"String","defaultValue":"dev"}]""",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
        var s = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepKey = "prod_only", Name = "ProdOnly", PreconditionExpression = "env == prod" };
        db.Workflows.Add(wf);
        db.WorkflowSteps.Add(s);
        await db.SaveChangesAsync();

        var dispatcher = new RecordingDispatcher();
        var orch = new WorkflowOrchestrator(db, dispatcher, NullLogger<WorkflowOrchestrator>.Instance);
        var run = await orch.StartRunAsync(wf.Id, "Manual", "tester");

        Assert.Empty(dispatcher.Dispatched);
        var sr = await db.StepRuns.FirstAsync(x => x.WorkflowRunId == run.Id);
        Assert.Equal(nameof(StepRunStatus.Skipped), sr.Status);
        Assert.Equal("Succeeded", run.Status);
    }

    private sealed class RecordingDispatcher : IStepDispatcher
    {
        public List<StepDispatchMessage> Dispatched { get; } = [];
        public Task DispatchAsync(StepDispatchMessage message, CancellationToken ct = default)
        {
            Dispatched.Add(message);
            return Task.CompletedTask;
        }
    }
}
