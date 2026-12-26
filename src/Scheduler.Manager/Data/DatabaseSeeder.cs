using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Options;
using Scheduler.Manager.Security;

namespace Scheduler.Manager.Data;

public sealed class DatabaseSeeder(
    SchedulerDbContext db,
    PasswordHasherService passwordHasher,
    IOptions<SchedulerManagerOptions> options,
    ILogger<DatabaseSeeder> logger)
{
    public async Task SeedAsync(CancellationToken ct = default)
    {
        var opts = options.Value.Seed;
        if (!opts.Enabled)
        {
            return;
        }

        var now = DateTime.UtcNow;

        await SeedRolesAndAdminAsync(opts, now, ct);
        await SeedCalendarsAsync(now, ct);
        await SeedSampleWorkflowsAsync(now, ct);
    }

    private async Task SeedRolesAndAdminAsync(SeedOptions opts, DateTime now, CancellationToken ct)
    {
        var roleDefinitions = new[]
        {
            ("Admin", "Full administrative access", """["*"]"""),
            ("Operator", "Can manage workflows, schedules, and trigger runs", """["workflows:*","runs:*","calendars:read","agents:read"]"""),
            ("Viewer", "Read-only access to workflows and runs", """["workflows:read","runs:read","calendars:read","agents:read"]""")
        };

        foreach (var (name, desc, perms) in roleDefinitions)
        {
            if (!await db.Roles.AnyAsync(r => r.Name == name, ct))
            {
                db.Roles.Add(new Role
                {
                    Id = Guid.NewGuid(),
                    Name = name,
                    Description = desc,
                    PermissionsJson = perms
                });
            }
        }

        await db.SaveChangesAsync(ct);

        var adminUsername = string.IsNullOrWhiteSpace(opts.AdminUsername) ? "admin" : opts.AdminUsername;
        if (!await db.Users.AnyAsync(u => u.Username == adminUsername, ct))
        {
            var password = Environment.GetEnvironmentVariable("SCHEDULER_ADMIN_PASSWORD");
            if (string.IsNullOrWhiteSpace(password))
            {
                password = opts.AdminPassword;
            }

            if (string.IsNullOrWhiteSpace(password))
            {
                password = "Admin@12345!";
                logger.LogWarning("SCHEDULER_ADMIN_PASSWORD not set; seeding default admin with fallback development password. Change this immediately outside local dev.");
            }

            var adminRole = await db.Roles.FirstAsync(r => r.Name == "Admin", ct);
            var admin = new User
            {
                Id = Guid.NewGuid(),
                Username = adminUsername,
                DisplayName = "System Administrator",
                Email = "admin@localhost",
                PasswordHash = passwordHasher.HashPassword(password),
                AuthProvider = "Local",
                IsActive = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            db.Users.Add(admin);
            db.UserRoles.Add(new UserRole { UserId = admin.Id, RoleId = adminRole.Id });
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task SeedCalendarsAsync(DateTime now, CancellationToken ct)
    {
        var calendars = new (string Code, string Name, string Desc, string Tz, (DateOnly Date, string Name)[] Holidays)[]
        {
            ("US_GENERAL", "US General Holidays", "Standard US federal/general holidays", "America/New_York",
            [
                (new(2025, 1, 1), "New Year's Day"),
                (new(2025, 7, 4), "Independence Day"),
                (new(2025, 12, 25), "Christmas Day"),
                (new(2026, 1, 1), "New Year's Day"),
                (new(2026, 7, 4), "Independence Day"),
                (new(2026, 11, 26), "Thanksgiving Day"),
                (new(2026, 12, 25), "Christmas Day"),
                (new(2027, 1, 1), "New Year's Day"),
                (new(2027, 7, 4), "Independence Day"),
                (new(2027, 12, 25), "Christmas Day")
            ]),
            ("US_BANK", "US Bank Holidays", "US Federal Reserve banking holidays", "America/New_York",
            [
                (new(2025, 1, 1), "New Year's Day"),
                (new(2025, 10, 13), "Columbus Day"),
                (new(2025, 11, 11), "Veterans Day"),
                (new(2025, 12, 25), "Christmas Day"),
                (new(2026, 1, 1), "New Year's Day"),
                (new(2026, 7, 4), "Independence Day"),
                (new(2026, 10, 12), "Columbus Day"),
                (new(2026, 11, 11), "Veterans Day"),
                (new(2026, 11, 26), "Thanksgiving Day"),
                (new(2026, 12, 25), "Christmas Day"),
                (new(2027, 1, 1), "New Year's Day"),
                (new(2027, 10, 11), "Columbus Day"),
                (new(2027, 11, 11), "Veterans Day"),
                (new(2027, 12, 25), "Christmas Day")
            ]),
            ("UK", "UK Bank Holidays", "United Kingdom bank holidays (England & Wales)", "Europe/London",
            [
                (new(2025, 1, 1), "New Year's Day"),
                (new(2025, 4, 18), "Good Friday"),
                (new(2025, 12, 25), "Christmas Day"),
                (new(2025, 12, 26), "Boxing Day"),
                (new(2026, 1, 1), "New Year's Day"),
                (new(2026, 4, 3), "Good Friday"),
                (new(2026, 4, 6), "Easter Monday"),
                (new(2026, 12, 25), "Christmas Day"),
                (new(2026, 12, 28), "Boxing Day (Substitute)"),
                (new(2027, 1, 1), "New Year's Day"),
                (new(2027, 12, 25), "Christmas Day"),
                (new(2027, 12, 27), "Boxing Day (Substitute)")
            ])
        };

        foreach (var (code, name, desc, tz, holidays) in calendars)
        {
            var cal = await db.Calendars.Include(c => c.Holidays).FirstOrDefaultAsync(c => c.Code == code, ct);
            if (cal is null)
            {
                cal = new Calendar
                {
                    Id = Guid.NewGuid(),
                    Code = code,
                    Name = name,
                    Description = desc,
                    TimeZoneId = tz,
                    IsActive = true,
                    CreatedAtUtc = now
                };
                db.Calendars.Add(cal);
                await db.SaveChangesAsync(ct);
            }

            var existingDates = cal.Holidays.Select(h => h.HolidayDate).ToHashSet();
            foreach (var (date, holidayName) in holidays)
            {
                if (existingDates.Add(date))
                {
                    db.CalendarHolidays.Add(new CalendarHoliday
                    {
                        Id = Guid.NewGuid(),
                        CalendarId = cal.Id,
                        HolidayDate = date,
                        Name = holidayName
                    });
                }
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task SeedSampleWorkflowsAsync(DateTime now, CancellationToken ct)
    {
        if (!await db.Workflows.AnyAsync(w => w.Key == "sample-sequential-pipeline" && w.Version == 1, ct))
        {
            var wf = new Workflow
            {
                Id = Guid.NewGuid(),
                Key = "sample-sequential-pipeline",
                Name = "Sample Sequential Pipeline",
                Description = "Demonstrates sequential step execution: extract -> transform -> load.",
                Version = 1,
                IsActive = true,
                VariablesJson = """[{"name":"run_date","type":"Date","formula":"biz_today('US_GENERAL')"}]""",
                CreatedBy = "system",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            var extract = NewEchoStep(wf.Id, "step_extract", "Extract Data", 100, 120);
            var transform = NewEchoStep(wf.Id, "step_transform", "Transform Data", 360, 120);
            var load = NewEchoStep(wf.Id, "step_load", "Load Data", 620, 120);

            db.Workflows.Add(wf);
            db.WorkflowSteps.AddRange(extract, transform, load);
            db.StepDependencies.AddRange(
                new StepDependency { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepId = transform.Id, DependsOnStepId = extract.Id, Condition = "on_success" },
                new StepDependency { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepId = load.Id, DependsOnStepId = transform.Id, Condition = "on_success" });
            await db.SaveChangesAsync(ct);
        }

        if (!await db.Workflows.AnyAsync(w => w.Key == "sample-parallel-diamond" && w.Version == 1, ct))
        {
            var wf = new Workflow
            {
                Id = Guid.NewGuid(),
                Key = "sample-parallel-diamond",
                Name = "Sample Parallel Diamond",
                Description = "Demonstrates fan-out/fan-in: start -> [branch_a, branch_b] -> join.",
                Version = 1,
                IsActive = true,
                VariablesJson = """[{"name":"biz_date","type":"Date","formula":"biz_prev('US_BANK')"}]""",
                CreatedBy = "system",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            var start = NewEchoStep(wf.Id, "step_start", "Start", 100, 200);
            var branchA = NewEchoStep(wf.Id, "step_branch_a", "Branch A", 360, 100);
            var branchB = NewEchoStep(wf.Id, "step_branch_b", "Branch B", 360, 300);
            var join = NewEchoStep(wf.Id, "step_join", "Join", 620, 200, joinCondition: "all_succeeded");

            db.Workflows.Add(wf);
            db.WorkflowSteps.AddRange(start, branchA, branchB, join);
            db.StepDependencies.AddRange(
                new StepDependency { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepId = branchA.Id, DependsOnStepId = start.Id, Condition = "on_success" },
                new StepDependency { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepId = branchB.Id, DependsOnStepId = start.Id, Condition = "on_success" },
                new StepDependency { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepId = join.Id, DependsOnStepId = branchA.Id, Condition = "on_success" },
                new StepDependency { Id = Guid.NewGuid(), WorkflowId = wf.Id, StepId = join.Id, DependsOnStepId = branchB.Id, Condition = "on_success" });
            await db.SaveChangesAsync(ct);
        }
    }

    private static WorkflowStep NewEchoStep(
        Guid workflowId,
        string stepKey,
        string name,
        double x,
        double y,
        string joinCondition = "all_succeeded") => new()
    {
        Id = Guid.NewGuid(),
        WorkflowId = workflowId,
        StepKey = stepKey,
        Name = name,
        StepType = "echo",
        TargetSelectorJson = """{"mode":"co-located"}""",
        InputsJson = $$"""{"message":"Executed {{stepKey}}"}""",
        OutputsJson = "{}",
        RetryPolicyJson = """{"maxAttempts":1,"backoffSeconds":5}""",
        TimeoutSeconds = 60,
        OnFailure = "abort",
        JoinCondition = joinCondition,
        PositionX = x,
        PositionY = y
    };
}
