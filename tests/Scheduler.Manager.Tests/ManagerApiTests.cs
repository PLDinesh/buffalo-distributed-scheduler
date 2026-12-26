using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Scheduler.Manager.Data;
using Scheduler.Manager.Security;
using Xunit;

namespace Scheduler.Manager.Tests;

public sealed class ManagerApiTests : IClassFixture<ManagerApiTests.TestFactory>
{
    private readonly HttpClient _client;
    private readonly TestFactory _factory;

    public ManagerApiTests(TestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    internal static void AuthorizeAs(HttpClient client, IServiceProvider services, params string[] roles)
    {
        var jwt = services.GetRequiredService<JwtTokenService>();
        var token = jwt.IssueToken(new AuthenticatedUser(Guid.NewGuid(), "test-user", "Test User", "Local", roles));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    [Fact]
    public async Task Health_ReturnsOk()
    {
        var response = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Ready_ReturnsOk()
    {
        var response = await _client.GetAsync("/ready");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ProtectedEndpoints_Unauthenticated_ReturnUnauthorized()
    {
        var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/workflows")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/runs")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/agents")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/calendars")).StatusCode);
    }

    [Fact]
    public async Task AdminEndpoint_WithViewerRole_ReturnsForbidden()
    {
        var viewerClient = _factory.CreateClient();
        AuthorizeAs(viewerClient, _factory.Services, "Viewer");

        var resp = await viewerClient.PostAsJsonAsync("/api/secrets", new UpsertSecretRequest("k", "v", null));
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task PostWorkflow_CyclicDag_ReturnsBadRequestProblemDetails()
    {
        var client = _factory.CreateClient();
        AuthorizeAs(client, _factory.Services, "Admin");

        var request = new CreateWorkflowRequest(
            Key: "cyclic-test",
            Name: "Cyclic Test",
            Description: null,
            VariablesJson: "[]",
            Steps:
            [
                new("step_a", "A", "echo", null, null, null, null, 60, "abort", "all_succeeded"),
                new("step_b", "B", "echo", null, null, null, null, 60, "abort", "all_succeeded")
            ],
            Dependencies:
            [
                new("step_b", "step_a"),
                new("step_a", "step_b")
            ]);

        var response = await client.PostAsJsonAsync("/api/workflows", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task PostAndPutWorkflow_ValidDag_UpdatesVariablesAndSteps()
    {
        var client = _factory.CreateClient();
        AuthorizeAs(client, _factory.Services, "Admin");

        var key = $"valid-dag-{Guid.NewGuid():N}";
        var request = new CreateWorkflowRequest(
            Key: key,
            Name: "Valid Diamond",
            Description: "A -> [B, C] -> D",
            VariablesJson: "[]",
            Steps:
            [
                new("A", "A", "echo", null, null, null, null, 60, "abort", "all_succeeded"),
                new("B", "B", "echo", null, null, null, null, 60, "abort", "all_succeeded"),
                new("C", "C", "echo", null, null, null, null, 60, "abort", "all_succeeded"),
                new("D", "D", "echo", null, null, null, null, 60, "abort", "all_succeeded")
            ],
            Dependencies:
            [
                new("B", "A"),
                new("C", "A"),
                new("D", "B"),
                new("D", "C")
            ]);

        var response = await client.PostAsJsonAsync("/api/workflows", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<IdDto>();
        Assert.NotNull(created);

        // Update workflow name and variables
        var updateReq = new UpdateWorkflowRequest(
            Name: "Updated Diamond",
            Description: "Updated",
            VariablesJson: """[{"name":"env","type":"String","defaultValue":"prod"}]""",
            Steps: request.Steps,
            Dependencies: request.Dependencies,
            SaveAsNewVersion: false);

        var putResp = await client.PutAsJsonAsync($"/api/workflows/{created.Id}", updateReq);
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
    }

    [Fact]
    public async Task CalendarAndHolidayCrud_Works()
    {
        var client = _factory.CreateClient();
        AuthorizeAs(client, _factory.Services, "Admin");

        var calResp = await client.PostAsJsonAsync("/api/calendars", new CreateCalendarRequest($"TEST_{Guid.NewGuid():N}"[..12], "Test Cal", "Desc", "UTC"));
        Assert.Equal(HttpStatusCode.Created, calResp.StatusCode);
        var cal = await calResp.Content.ReadFromJsonAsync<IdDto>();
        Assert.NotNull(cal);

        var putCal = await client.PutAsJsonAsync($"/api/calendars/{cal.Id}", new UpdateCalendarRequest("Renamed Cal", "New Desc", "Europe/London", true));
        Assert.Equal(HttpStatusCode.OK, putCal.StatusCode);

        var addHol = await client.PostAsJsonAsync($"/api/calendars/{cal.Id}/holidays", new AddHolidayRequest(new DateOnly(2026, 12, 25), "Christmas"));
        Assert.Equal(HttpStatusCode.Created, addHol.StatusCode);
        var hol = await addHol.Content.ReadFromJsonAsync<IdDto>();
        Assert.NotNull(hol);

        var putHol = await client.PutAsJsonAsync($"/api/calendars/{cal.Id}/holidays/{hol.Id}", new AddHolidayRequest(new DateOnly(2026, 12, 26), "Boxing Day"));
        Assert.Equal(HttpStatusCode.OK, putHol.StatusCode);

        var delHol = await client.DeleteAsync($"/api/calendars/{cal.Id}/holidays/{hol.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delHol.StatusCode);
    }

    [Fact]
    public async Task AgentAddAndConnectionTest_Work()
    {
        var client = _factory.CreateClient();
        AuthorizeAs(client, _factory.Services, "Admin");

        var agentResp = await client.PostAsJsonAsync("/api/agents", new CreateAgentRequest(
            $"multi-agent-{Guid.NewGuid():N}"[..20],
            "host-01",
            "Windows",
            "X64",
            IsCoLocated: false,
            Queues: ["etl", "default"],
            SupportedStepTypes: ["python", "powershell", "database", "etl"]));
        Assert.Equal(HttpStatusCode.Created, agentResp.StatusCode);

        var testResp = await client.PostAsJsonAsync("/api/connections/test", new TestConnectionRequest("db:invalid", """{"connectionString":"x"}"""));
        Assert.Equal(HttpStatusCode.OK, testResp.StatusCode);
        var body = await testResp.Content.ReadAsStringAsync();
        Assert.Contains("Unsupported database provider", body);
    }

    private sealed record IdDto(Guid Id);

    public sealed class TestFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<SchedulerDbContext>>();
                services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<SchedulerDbContext>>();
                var dbName = $"manager-api-test-{Guid.NewGuid():N}";
                services.AddDbContext<SchedulerDbContext>(options =>
                    options.UseInMemoryDatabase(dbName));
            });
        }
    }
}
