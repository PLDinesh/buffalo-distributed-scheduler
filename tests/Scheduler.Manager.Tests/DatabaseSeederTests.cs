using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Scheduler.Manager.Data;
using Scheduler.Manager.Options;
using Scheduler.Manager.Security;
using Xunit;

namespace Scheduler.Manager.Tests;

public sealed class DatabaseSeederTests
{
    [Fact]
    public async Task SeedAsync_CalledTwice_IsIdempotent()
    {
        var dbOptions = new DbContextOptionsBuilder<SchedulerDbContext>()
            .UseInMemoryDatabase($"seeder-test-{Guid.NewGuid():N}")
            .Options;

        await using var db = new SchedulerDbContext(dbOptions);
        var managerOptions = Microsoft.Extensions.Options.Options.Create(new SchedulerManagerOptions
        {
            Seed = new SeedOptions { Enabled = true, AdminUsername = "admin", AdminPassword = "TestPassword!1" }
        });

        var seeder = new DatabaseSeeder(db, new PasswordHasherService(), managerOptions, NullLogger<DatabaseSeeder>.Instance);

        await seeder.SeedAsync();
        await seeder.SeedAsync();

        Assert.Equal(3, await db.Roles.CountAsync());
        Assert.Equal(1, await db.Users.CountAsync());
        Assert.Equal(3, await db.Calendars.CountAsync());
        Assert.True(await db.CalendarHolidays.CountAsync() >= 20);
        Assert.Equal(2, await db.Workflows.CountAsync());
        Assert.Equal(7, await db.WorkflowSteps.CountAsync()); // 3 sequential + 4 diamond
    }
}
