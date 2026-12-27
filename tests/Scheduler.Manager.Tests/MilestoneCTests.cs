using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Services;
using Scheduler.Shared.Messaging;
using Scheduler.Shared.Models;
using Xunit;

namespace Scheduler.Manager.Tests;

public sealed class MilestoneCTests
{
    private static SchedulerDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<SchedulerDbContext>()
            .UseInMemoryDatabase($"milestone-c-{Guid.NewGuid():N}")
            .Options);

    [Fact]
    public async Task SubWorkflow_WaitForCompletion_CompletesParentWhenChildFinishes()
    {
        await using var db = CreateDb();
        var childWf = new Workflow { Id = Guid.NewGuid(), Key = "child-wf", Name = "Child", Version = 1, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow };
        var childStep = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = childWf.Id, StepKey = "child_echo", Name = "ChildEcho", StepType = "echo" };
        childWf.Steps.Add(childStep);

        var parentWf = new Workflow { Id = Guid.NewGuid(), Key = "parent-wf", Name = "Parent", Version = 1, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow };
        var parentStep = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowId = parentWf.Id,
            StepKey = "invoke_child",
            Name = "InvokeChild",
            StepType = "trigger_workflow",
            InputsJson = """{"workflowKey":"child-wf","waitForCompletion":true}"""
        };
        parentWf.Steps.Add(parentStep);

        db.Workflows.AddRange(childWf, parentWf);
        await db.SaveChangesAsync();

        var dispatcher = new RecordingDispatcher();
        var orch = new WorkflowOrchestrator(db, dispatcher, NullLogger<WorkflowOrchestrator>.Instance);

        var parentRun = await orch.StartRunAsync(parentWf.Id, "Manual", "tester");
        Assert.Equal("Running", parentRun.Status);
        Assert.Single(dispatcher.Dispatched);
        Assert.Equal("child_echo", dispatcher.Dispatched[0].StepKey);

        var childRunId = dispatcher.Dispatched[0].RunId;
        var childStepRunId = dispatcher.Dispatched[0].StepRunId;

        await orch.ProcessReceiptAsync(new StepReceiptMessage(
            "child-done", childRunId, childStepRunId, "child_echo", Guid.NewGuid(), 1,
            StepRunStatus.Succeeded, 0, null, null, DateTime.UtcNow, DateTime.UtcNow));

        var refreshedParent = await db.WorkflowRuns.FirstAsync(r => r.Id == parentRun.Id);
        Assert.Equal("Succeeded", refreshedParent.Status);
    }

    [Fact]
    public async Task SubWorkflow_RecursionGuard_FailsAtMaxDepth()
    {
        await using var db = CreateDb();
        var wf = new Workflow { Id = Guid.NewGuid(), Key = "loop-wf", Name = "Loop", Version = 1, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow };
        wf.Steps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowId = wf.Id,
            StepKey = "recurse",
            Name = "Recurse",
            StepType = "trigger_workflow",
            InputsJson = """{"workflowKey":"loop-wf","waitForCompletion":true}"""
        });
        db.Workflows.Add(wf);
        await db.SaveChangesAsync();

        var orch = new WorkflowOrchestrator(db, new RecordingDispatcher(), NullLogger<WorkflowOrchestrator>.Instance);
        var run = await orch.StartRunAsync(wf.Id, "Manual", "tester", nestingDepth: 5);
        Assert.Equal("Failed", run.Status);
        var sr = await db.StepRuns.FirstAsync(s => s.WorkflowRunId == run.Id);
        Assert.Contains("nesting depth", sr.ErrorMessage);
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
