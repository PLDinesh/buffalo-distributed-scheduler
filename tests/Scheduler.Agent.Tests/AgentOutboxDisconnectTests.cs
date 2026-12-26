using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Scheduler.Agent.Options;
using Scheduler.Agent.Services;
using Scheduler.Agent.Storage;
using Scheduler.Executors.Core;
using Scheduler.Executors.Scripts;
using Scheduler.Shared.Messaging;
using Scheduler.Shared.Models;
using Xunit;

namespace Scheduler.Agent.Tests;

public sealed class AgentOutboxDisconnectTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sched-agent-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task SqliteStore_UsesWalMode_AndReplaysOfflineReceiptsInOrderOnReconnect()
    {
        var dbPath = Path.Combine(_tempDir, "agent-state.db");
        using var store = new AgentLocalStore(dbPath);
        await store.InitializeAsync();

        var journalMode = await store.GetJournalModeAsync();
        Assert.Equal("wal", journalMode);

        var fakeManager = new FakeManagerApiClient { IsOnline = false };
        var opts = Microsoft.Extensions.Options.Options.Create(new AgentOptions
        {
            AgentId = Guid.NewGuid(),
            DataDirectory = _tempDir,
            WorkspacesDirectory = Path.Combine(_tempDir, "ws")
        });

        var replay = new OutboxReplayService(store, fakeManager, opts, NullLogger<OutboxReplayService>.Instance);
        var registry = new StepExecutorRegistry([new EchoStepExecutor()]);
        var coordinator = new StepExecutionCoordinator(store, registry, replay, opts, NullLogger<StepExecutionCoordinator>.Instance);

        var runId = Guid.NewGuid();
        var dispatch1 = new StepDispatchMessage(runId, Guid.NewGuid(), Guid.NewGuid(), "step_1", "echo", 1, 30, """{"message":"first"}""", new());
        var dispatch2 = new StepDispatchMessage(runId, Guid.NewGuid(), Guid.NewGuid(), "step_2", "echo", 1, 30, """{"message":"second"}""", new());

        // Execute while Manager is unreachable
        var receipt1 = await coordinator.ExecuteAsync(dispatch1);
        var receipt2 = await coordinator.ExecuteAsync(dispatch2);

        Assert.Equal(StepRunStatus.Succeeded, receipt1.Status);
        Assert.Equal(StepRunStatus.Succeeded, receipt2.Status);
        Assert.Empty(fakeManager.ReceivedReceipts);
        Assert.Equal(2, (await store.GetPendingReceiptsAsync()).Count);
        Assert.Equal(2, (await store.GetPendingLogChunksAsync()).Count);

        // Restore connectivity and replay
        fakeManager.IsOnline = true;
        var (delivered, chunksUploaded) = await replay.ReplayPendingAsync();

        Assert.Equal(2, delivered);
        Assert.Equal(2, chunksUploaded);
        Assert.Empty(await store.GetPendingReceiptsAsync());
        Assert.Equal(2, fakeManager.ReceivedReceipts.Count);
        Assert.Contains("step_1", fakeManager.ReceivedReceipts[0].Json);
        Assert.Contains("step_2", fakeManager.ReceivedReceipts[1].Json);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private sealed class FakeManagerApiClient : IManagerApiClient
    {
        public bool IsOnline { get; set; }
        public List<(Guid RunId, Guid StepRunId, string Json)> ReceivedReceipts { get; } = [];
        public List<PendingLogChunkRow> ReceivedChunks { get; } = [];

        public Task<bool> RegisterAgentAsync(AgentRegistrationRequest request, CancellationToken ct = default) => Task.FromResult(IsOnline);
        public Task<bool> SendHeartbeatAsync(AgentHeartbeatMessage heartbeat, CancellationToken ct = default) => Task.FromResult(IsOnline);

        public Task<bool> SubmitReceiptAsync(Guid runId, Guid stepRunId, string receiptJson, CancellationToken ct = default)
        {
            if (!IsOnline) return Task.FromResult(false);
            ReceivedReceipts.Add((runId, stepRunId, receiptJson));
            return Task.FromResult(true);
        }

        public Task<bool> UploadLogChunkAsync(PendingLogChunkRow chunk, CancellationToken ct = default)
        {
            if (!IsOnline) return Task.FromResult(false);
            ReceivedChunks.Add(chunk);
            return Task.FromResult(true);
        }
    }
}
