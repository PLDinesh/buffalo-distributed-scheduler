using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Scheduler.Agent.Options;
using Scheduler.Agent.Services;
using Scheduler.Agent.Storage;
using Scheduler.Executors.Core;
using Scheduler.Executors.Scripts;
using Scheduler.Manager.Data;
using Scheduler.Shared.Messaging;
using Scheduler.Shared.Models;
using Xunit;

namespace Scheduler.IntegrationTests;

public sealed class EndToEndWorkflowTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sched-e2e-{Guid.NewGuid():N}");

    [Fact]
    public async Task EndToEnd_ManagerAndAgent_ExecutesWorkflowReplaysReceiptsAndReassemblesLogs()
    {
        await using var factory = new E2EFactory();
        var client = factory.CreateClient();
        var jwt = factory.Services.GetRequiredService<Scheduler.Manager.Security.JwtTokenService>();
        var token = jwt.IssueToken(new Scheduler.Manager.Security.AuthenticatedUser(Guid.NewGuid(), "e2e-admin", "E2E Admin", "Local", ["Admin"]));
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        // 1. Create a 2-step sequential workflow
        var createWf = new CreateWorkflowRequest(
            Key: "e2e-seq",
            Name: "E2E Sequential",
            Description: "Integration test workflow",
            VariablesJson: "[]",
            Steps:
            [
                new("step_1", "Step 1", "echo", """{"mode":"co-located"}""", """{"message":"hello from step_1 secret=TopSecret!"}""", null, null, 30, "abort", "all_succeeded"),
                new("step_2", "Step 2", "echo", """{"mode":"co-located"}""", """{"message":"hello from step_2"}""", null, null, 30, "abort", "all_succeeded")
            ],
            Dependencies:
            [
                new("step_2", "step_1")
            ]);

        var wfResp = await client.PostAsJsonAsync("/api/workflows", createWf);
        Assert.Equal(HttpStatusCode.Created, wfResp.StatusCode);
        var wfCreated = await wfResp.Content.ReadFromJsonAsync<CreatedIdDto>();
        Assert.NotNull(wfCreated);

        // 2. Trigger run
        var runResp = await client.PostAsJsonAsync($"/api/workflows/{wfCreated.Id}/runs", new TriggerRunRequest("e2e-test"));
        Assert.Equal(HttpStatusCode.Created, runResp.StatusCode);
        var runCreated = await runResp.Content.ReadFromJsonAsync<CreatedIdDto>();
        Assert.NotNull(runCreated);

        // 3. Spin up Agent local SQLite WAL store + coordinator pointing at in-memory Manager client
        var dbPath = Path.Combine(_tempDir, "agent.db");
        using var store = new AgentLocalStore(dbPath);
        await store.InitializeAsync();
        Assert.Equal("wal", await store.GetJournalModeAsync());

        var managerApi = new ManagerApiClient(client, NullLogger<ManagerApiClient>.Instance);
        var agentOpts = Microsoft.Extensions.Options.Options.Create(new AgentOptions
        {
            AgentId = Guid.NewGuid(),
            DataDirectory = _tempDir,
            WorkspacesDirectory = Path.Combine(_tempDir, "ws"),
            IsCoLocated = true
        });

        var replay = new OutboxReplayService(store, managerApi, agentOpts, NullLogger<OutboxReplayService>.Instance);
        var coordinator = new StepExecutionCoordinator(
            store,
            new StepExecutorRegistry([new EchoStepExecutor()]),
            replay,
            agentOpts,
            NullLogger<StepExecutionCoordinator>.Instance);

        // Fetch run to get stepRun IDs
        var runDetails = await client.GetFromJsonAsync<RunDto>($"/api/runs/{runCreated.Id}");
        Assert.NotNull(runDetails);
        var s1 = runDetails.StepRuns.First(s => s.StepKey == "step_1");
        var s2 = runDetails.StepRuns.First(s => s.StepKey == "step_2");

        // 4. Execute step_1 and step_2 via Agent coordinator
        var r1 = await coordinator.ExecuteAsync(new StepDispatchMessage(
            runCreated.Id, s1.Id, s1.StepId, "step_1", "echo", 1, 30,
            """{"message":"hello from step_1 secret=TopSecret!"}""", new(), SecretsToRedact: ["TopSecret!"]));
        var r2 = await coordinator.ExecuteAsync(new StepDispatchMessage(
            runCreated.Id, s2.Id, s2.StepId, "step_2", "echo", 1, 30,
            """{"message":"hello from step_2"}""", new()));

        Assert.Equal(StepRunStatus.Succeeded, r1.Status);
        Assert.Equal(StepRunStatus.Succeeded, r2.Status);

        // 5. Verify Manager finalized workflow as Succeeded and reassembled redacted logs
        var finalRun = await client.GetFromJsonAsync<RunDto>($"/api/runs/{runCreated.Id}");
        Assert.NotNull(finalRun);
        Assert.Equal("Succeeded", finalRun.Status);

        var step1Logs = await client.GetStringAsync($"/api/runs/{runCreated.Id}/steps/{s1.Id}/logs");
        Assert.Contains("hello from step_1", step1Logs);
        Assert.DoesNotContain("TopSecret!", step1Logs);
        Assert.Contains("[REDACTED]", step1Logs);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private sealed record CreatedIdDto(Guid Id);
    private sealed record RunDto(Guid Id, string Status, List<StepRunDto> StepRuns);
    private sealed record StepRunDto(Guid Id, Guid StepId, string StepKey, string Status);

    private sealed class E2EFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<SchedulerDbContext>>();
                services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<SchedulerDbContext>>();
                var dbName = $"e2e-db-{Guid.NewGuid():N}";
                services.AddDbContext<SchedulerDbContext>(o => o.UseInMemoryDatabase(dbName));
            });
        }
    }
}
