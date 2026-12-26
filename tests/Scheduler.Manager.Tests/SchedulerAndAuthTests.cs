using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Scheduling;
using Scheduler.Manager.Security;
using Scheduler.Shared.Calendars;
using Xunit;

namespace Scheduler.Manager.Tests;

public sealed class SchedulerAndAuthTests : IClassFixture<ManagerApiTests.TestFactory>
{
    private readonly HttpClient _client;

    public SchedulerAndAuthTests(ManagerApiTests.TestFactory factory)
    {
        _client = factory.CreateClient();
        ManagerApiTests.AuthorizeAs(_client, factory.Services, "Admin");
    }

    [Fact]
    public void ScheduleEvaluator_CronAndBusinessCalendar_CalculateNextUtc()
    {
        var utcNow = new DateTime(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);
        var nextCron = ScheduleEvaluator.GetNextCronUtc("0 9 * * *", "UTC", utcNow);
        Assert.Equal(new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc), nextCron);

        var cal = new BusinessCalendar("US", "US", [new DateOnly(2026, 5, 1)]);
        var registry = new CalendarRegistry([cal], "US");

        // May 1 is holiday, May 2-3 weekend -> 1st business day is May 4 (Mon)
        var nextBiz = ScheduleEvaluator.GetNextBusinessCalendarUtc(
            new BusinessCalendarScheduleConfig("nth_business_day", N: 1, TimeOfDay: "09:00", TimeZoneId: "UTC"),
            registry,
            utcNow);

        Assert.Equal(new DateTime(2026, 5, 4, 9, 0, 0, DateTimeKind.Utc), nextBiz);

        var lastBiz = ScheduleEvaluator.GetNextBusinessCalendarUtc(
            new BusinessCalendarScheduleConfig("last_business_day", TimeOfDay: "17:00", TimeZoneId: "UTC"),
            registry,
            utcNow);

        // May 31, 2026 is Sunday -> last business day is Friday May 29
        Assert.Equal(new DateTime(2026, 5, 29, 17, 0, 0, DateTimeKind.Utc), lastBiz);
    }

    [Fact]
    public async Task OverlapPolicyEvaluator_EnforcesAllFourPolicies()
    {
        var dbOpts = new DbContextOptionsBuilder<SchedulerDbContext>()
            .UseInMemoryDatabase($"overlap-{Guid.NewGuid():N}")
            .Options;
        await using var db = new SchedulerDbContext(dbOpts);

        var wfId = Guid.NewGuid();
        db.WorkflowRuns.Add(new WorkflowRun { Id = Guid.NewGuid(), WorkflowId = wfId, Status = "Running", QueuedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        Assert.True((await OverlapPolicyEvaluator.EvaluateAsync(db, wfId, "allow")).ShouldStart);
        Assert.False((await OverlapPolicyEvaluator.EvaluateAsync(db, wfId, "skip")).ShouldStart);
        Assert.True((await OverlapPolicyEvaluator.EvaluateAsync(db, wfId, "queue_one")).ShouldStart);

        db.WorkflowRuns.Add(new WorkflowRun { Id = Guid.NewGuid(), WorkflowId = wfId, Status = "Queued", QueuedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Assert.False((await OverlapPolicyEvaluator.EvaluateAsync(db, wfId, "queue_one")).ShouldStart);

        Assert.True((await OverlapPolicyEvaluator.EvaluateAsync(db, wfId, "cancel_previous")).ShouldStart);
        Assert.All(await db.WorkflowRuns.Where(r => r.WorkflowId == wfId).ToListAsync(), r => Assert.Equal("Cancelled", r.Status));
    }

    [Fact]
    public void EncryptionAndJwt_RoundTripCleanly()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Scheduler:EncryptionKey"] = Convert.ToBase64String(new byte[32]),
                ["Scheduler:JwtSecret"] = "super-secret-unit-test-signing-key-1234567890"
            })
            .Build();

        var enc = new EncryptionService(NullLogger<EncryptionService>.Instance, config);
        var cipher = enc.Encrypt("top-secret-password");
        Assert.DoesNotContain("top-secret-password", cipher);
        Assert.Equal("top-secret-password", enc.Decrypt(cipher));

        var jwt = new JwtTokenService(config, NullLogger<JwtTokenService>.Instance);
        var user = new AuthenticatedUser(Guid.NewGuid(), "alice", "Alice", "Local", ["Admin"]);
        var token = jwt.IssueToken(user);
        var principal = jwt.ValidateToken(token);
        Assert.NotNull(principal);
        Assert.True(principal.IsInRole("Admin"));
    }

    [Fact]
    public async Task SecretsApi_NeverReturnsPlaintextValue()
    {
        var post = await _client.PostAsJsonAsync("/api/secrets", new UpsertSecretRequest("db_pass", "UltraSecret99!", "Test"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        var body = await _client.GetStringAsync("/api/secrets");
        Assert.Contains("db_pass", body);
        Assert.DoesNotContain("UltraSecret99!", body);
    }
}
