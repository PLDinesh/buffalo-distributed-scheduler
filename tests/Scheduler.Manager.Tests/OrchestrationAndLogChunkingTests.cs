using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Services;
using Scheduler.Shared.Logging;
using Scheduler.Shared.Messaging;
using Scheduler.Shared.Models;
using Xunit;

namespace Scheduler.Manager.Tests;

public sealed class OrchestrationAndLogChunkingTests : IClassFixture<ManagerApiTests.TestFactory>
{
    private readonly HttpClient _client;

    public OrchestrationAndLogChunkingTests(ManagerApiTests.TestFactory factory)
    {
        _client = factory.CreateClient();
        ManagerApiTests.AuthorizeAs(_client, factory.Services, "Admin");
    }

    [Fact]
    public async Task DiamondDag_DispatchesDAfterBothBAndC_AndDeduplicatesDuplicateReceipt()
    {
        var dbOptions = new DbContextOptionsBuilder<SchedulerDbContext>()
            .UseInMemoryDatabase($"orch-test-{Guid.NewGuid():N}")
            .Options;

        await using var db = new SchedulerDbContext(dbOptions);
        var wf = new Workflow
        {
            Id = Guid.NewGuid(),
            Key = "diamond",
            Name = "Diamond",
            Version = 1,
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
        var a = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepKey = "A", Name = "A", StepType = "echo", JoinCondition = "all_succeeded" };
        var b = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepKey = "B", Name = "B", StepType = "echo", JoinCondition = "all_succeeded" };
        var c = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepKey = "C", Name = "C", StepType = "echo", JoinCondition = "all_succeeded" };
        var d = new WorkflowStep { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepKey = "D", Name = "D", StepType = "echo", JoinCondition = "all_succeeded" };

        db.Workflows.Add(wf);
        db.WorkflowSteps.AddRange(a, b, c, d);
        db.StepDependencies.AddRange(
            new StepDependency { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepId = b.Id, DependsOnStepId = a.Id, Condition = "on_success" },
            new StepDependency { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepId = c.Id, DependsOnStepId = a.Id, Condition = "on_success" },
            new StepDependency { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepId = d.Id, DependsOnStepId = b.Id, Condition = "on_success" },
            new StepDependency { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepId = d.Id, DependsOnStepId = c.Id, Condition = "on_success" });
        await db.SaveChangesAsync();

        var dispatcher = new RecordingDispatcher();
        var orchestrator = new WorkflowOrchestrator(db, dispatcher, NullLogger<WorkflowOrchestrator>.Instance);

        var run = await orchestrator.StartRunAsync(wf.Id, "Manual", "tester");
        Assert.Equal(["A"], dispatcher.Dispatched.Select(x => x.StepKey).ToList());

        StepRun StepRunFor(string key) => run.StepRuns.First(s => s.StepKey == key);

        // Complete A -> dispatches B and C
        var resA = await orchestrator.ProcessReceiptAsync(MakeReceipt(run.Id, StepRunFor("A").Id, "A", "idem-A"));
        Assert.False(resA.Duplicate);
        Assert.Equal(["B", "C"], resA.DispatchedSteps);

        // Replay A duplicate -> ignored idempotently
        var resADup = await orchestrator.ProcessReceiptAsync(MakeReceipt(run.Id, StepRunFor("A").Id, "A", "idem-A"));
        Assert.True(resADup.Duplicate);
        Assert.Empty(resADup.DispatchedSteps);

        // Complete B only -> D must NOT start yet
        var resB = await orchestrator.ProcessReceiptAsync(MakeReceipt(run.Id, StepRunFor("B").Id, "B", "idem-B"));
        Assert.Empty(resB.DispatchedSteps);

        // Complete C -> D now dispatches
        var resC = await orchestrator.ProcessReceiptAsync(MakeReceipt(run.Id, StepRunFor("C").Id, "C", "idem-C"));
        Assert.Equal(["D"], resC.DispatchedSteps);

        // Complete D -> workflow succeeds
        var resD = await orchestrator.ProcessReceiptAsync(MakeReceipt(run.Id, StepRunFor("D").Id, "D", "idem-D"));
        Assert.Equal("Succeeded", resD.WorkflowStatus);
    }

    [Fact]
    public async Task LogChunksApi_OutOfOrderAndRetry_ReassemblesByteForByte()
    {
        var runId = Guid.NewGuid();
        var stepRunId = Guid.NewGuid();
        var originalText = string.Concat(Enumerable.Repeat("INFO [Scheduler] step output line 0123456789\n", 500));
        var originalBytes = System.Text.Encoding.UTF8.GetBytes(originalText);

        var chunks = LogChunker.CompressAndChunk(originalBytes, maxChunkBytes: 128);
        Assert.True(chunks.Count >= 3);

        // Upload out of order and retry chunk 0 twice
        var uploadOrder = chunks.Reverse().Append(chunks[0]).ToList();
        foreach (var chunk in uploadOrder)
        {
            using var content = new ByteArrayContent(chunk.Data);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var resp = await _client.PostAsync(
                $"/api/runs/{runId}/steps/{stepRunId}/logs/chunks?chunkIndex={chunk.ChunkIndex}&totalChunks={chunk.TotalChunks}&sha256={chunk.Sha256Checksum}&isFinal={chunk.IsFinal.ToString().ToLowerInvariant()}",
                content);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        var reassembledBytes = await _client.GetByteArrayAsync($"/api/runs/{runId}/steps/{stepRunId}/logs");
        Assert.Equal(originalBytes, reassembledBytes);
    }

    private static StepReceiptMessage MakeReceipt(Guid runId, Guid stepRunId, string stepKey, string idemKey) =>
        new(idemKey, runId, stepRunId, stepKey, Guid.NewGuid(), 1, StepRunStatus.Succeeded, 0, null, null, DateTime.UtcNow, DateTime.UtcNow);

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
