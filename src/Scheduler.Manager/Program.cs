using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.Web;
using Scheduler.Executors.Database;
using Scheduler.Executors.Etl;
using Scheduler.Executors.Languages;
using Scheduler.Executors.Rules;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Endpoints;
using Scheduler.Manager.Options;
using Scheduler.Manager.Scheduling;
using Scheduler.Manager.Security;
using Scheduler.Manager.Services;
using Scheduler.Shared.Calendars;
using Scheduler.Shared.Dag;
using Scheduler.Shared.Logging;
using Scheduler.Shared.Messaging;
using Scheduler.Shared.Models;
using Scheduler.Shared.Variables;

NLogBootstrap.EnsureLogDirectory();
var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Information);
builder.Host.UseNLog();
NLogBootstrap.ConfigureOpenObserveAndRetention("Scheduler.Manager");

builder.Services.AddOptions<SchedulerManagerOptions>()
    .Bind(builder.Configuration.GetSection(SchedulerManagerOptions.SectionName))
    .ValidateOnStart();

var connectionString = builder.Configuration.GetConnectionString("SchedulerDb")
    ?? "Host=localhost;Port=5432;Database=scheduler;Username=scheduler;Password=change_me_local_dev";

builder.Services.AddDbContext<SchedulerDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddSingleton<PasswordHasherService>();
builder.Services.AddSingleton<EncryptionService>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<IStepDispatcher, NatsStepDispatcher>();
builder.Services.AddSingleton<EnvironmentProvisioner>();
builder.Services.AddSingleton<ConnectionTesterService>();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient<LocalLlmFormatAssistant>();
builder.Services.AddScoped<DatabaseSeeder>();
builder.Services.AddScoped<AuditLogService>();
builder.Services.AddScoped<AlertService>();
builder.Services.AddScoped<WorkflowOrchestrator>();
builder.Services.AddScoped<IAuthProvider, LocalAuthProvider>();
builder.Services.AddScoped<IAuthProvider, LdapAuthProvider>();

if (builder.Configuration.GetValue("Scheduler:EnableBackgroundServices", true) && !builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService<SchedulerBackgroundService>();
    builder.Services.AddHostedService<NatsQueueTriggerListener>();
}

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins("http://localhost:5173", "http://127.0.0.1:5173")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials());
});

var jwtSecret = Environment.GetEnvironmentVariable("SCHEDULER_JWT_SECRET")
                ?? builder.Configuration["Scheduler:JwtSecret"]
                ?? "dev-only-scheduler-jwt-signing-secret-min-32-chars!";
if (jwtSecret.Length < 32) jwtSecret = jwtSecret.PadRight(32, '!');

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = JwtTokenService.Issuer,
            ValidateAudience = true,
            ValidAudience = JwtTokenService.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ValidateLifetime = true
        };
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Authenticated", policy => policy.RequireAuthenticatedUser())
    .AddPolicy("Operator", policy => policy.RequireRole("Admin", "Operator"))
    .AddPolicy("Admin", policy => policy.RequireRole("Admin"));

builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwagger();
    app.UseSwaggerUI();
}

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<SchedulerDbContext>();
    var seeder = scope.ServiceProvider.GetRequiredService<DatabaseSeeder>();
    if (app.Configuration.GetValue("Scheduler:AutoMigrateOnStartup", false) && db.Database.IsRelational())
    {
        if (db.Database.GetMigrations().Any())
        {
            await db.Database.MigrateAsync();
        }
        else
        {
            await db.Database.EnsureCreatedAsync();
        }

        // Safe idempotent DDL guard for existing local PostgreSQL volumes
        await SchemaUpgradeGuard.EnsureSchemaAsync(db);

        await seeder.SeedAsync();
    }
}

// --- Public Health & Readiness ---
app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    service = "Scheduler.Manager",
    timestampUtc = DateTime.UtcNow
}))
.WithName("HealthCheck")
.WithTags("Health");

app.MapGet("/ready", async (SchedulerDbContext db, CancellationToken ct) =>
{
    try
    {
        var canConnect = await db.Database.CanConnectAsync(ct);
        return canConnect
            ? Results.Ok(new { status = "ready", database = "reachable", timestampUtc = DateTime.UtcNow })
            : Results.Json(new { status = "not_ready", database = "unreachable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (Exception ex)
    {
        return Results.Problem(title: "Database readiness check failed", detail: ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
})
.WithName("ReadinessCheck")
.WithTags("Health");

var api = app.MapGroup("/api");

// --- Auth ---
api.MapPost("/auth/login", async ([FromBody] LoginRequest req, IEnumerable<IAuthProvider> providers, JwtTokenService jwt, AuditLogService audit, CancellationToken ct) =>
{
    var providerName = string.IsNullOrWhiteSpace(req.Provider) ? "Local" : req.Provider;
    var provider = providers.FirstOrDefault(p => string.Equals(p.ProviderName, providerName, StringComparison.OrdinalIgnoreCase));
    if (provider is null)
    {
        return Results.Problem(title: "Unsupported auth provider", detail: $"Provider '{providerName}' is not registered.", statusCode: StatusCodes.Status400BadRequest);
    }

    var user = await provider.AuthenticateAsync(req.Username, req.Password, ct);
    if (user is null)
    {
        return Results.Problem(title: "Authentication failed", detail: "Invalid username or password.", statusCode: StatusCodes.Status401Unauthorized);
    }

    var token = jwt.IssueToken(user);
    await audit.RecordAsync(user.Username, "UserLoggedIn", "User", user.UserId.ToString(), new { provider = user.AuthProvider }, ct: ct);

    return Results.Ok(new { token, user });
})
.AllowAnonymous()
.WithTags("Auth");

api.MapGet("/auth/me", (ClaimsPrincipal principal) =>
{
    var sub = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
    var username = principal.FindFirstValue("unique_name") ?? principal.Identity?.Name ?? string.Empty;
    var displayName = principal.Identity?.Name ?? username;
    var authProvider = principal.FindFirstValue("auth_provider") ?? "Local";
    var roles = principal.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();

    return Results.Ok(new
    {
        userId = sub,
        username,
        displayName,
        authProvider,
        roles
    });
})
.RequireAuthorization("Authenticated")
.WithTags("Auth");

// --- Users & Roles (Admin only) ---
api.MapGet("/roles", async (SchedulerDbContext db, CancellationToken ct) =>
    Results.Ok(await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync(ct)))
    .RequireAuthorization("Admin")
    .WithTags("Admin");

api.MapGet("/users", async (SchedulerDbContext db, CancellationToken ct) =>
{
    var users = await db.Users
        .AsNoTracking()
        .Include(u => u.UserRoles)
        .ThenInclude(ur => ur.Role)
        .OrderBy(u => u.Username)
        .Select(u => new
        {
            u.Id,
            u.Username,
            u.DisplayName,
            u.Email,
            u.AuthProvider,
            u.IsActive,
            u.CreatedAtUtc,
            Roles = u.UserRoles.Select(ur => ur.Role.Name).ToList()
        })
        .ToListAsync(ct);

    return Results.Ok(users);
})
.RequireAuthorization("Admin")
.WithTags("Admin");

api.MapPost("/users", async ([FromBody] CreateUserRequest req, SchedulerDbContext db, PasswordHasherService hasher, AuditLogService audit, CancellationToken ct) =>
{
    if (await db.Users.AnyAsync(u => u.Username == req.Username, ct))
    {
        return Results.Problem(title: "Username already exists", detail: $"User '{req.Username}' already exists.", statusCode: StatusCodes.Status409Conflict);
    }

    var now = DateTime.UtcNow;
    var user = new User
    {
        Id = Guid.NewGuid(),
        Username = req.Username,
        DisplayName = req.DisplayName ?? req.Username,
        Email = req.Email ?? string.Empty,
        AuthProvider = string.IsNullOrWhiteSpace(req.AuthProvider) ? "Local" : req.AuthProvider,
        PasswordHash = string.IsNullOrWhiteSpace(req.Password) ? string.Empty : hasher.HashPassword(req.Password),
        IsActive = true,
        CreatedAtUtc = now,
        UpdatedAtUtc = now
    };
    db.Users.Add(user);

    var roleName = string.IsNullOrWhiteSpace(req.RoleName) ? "Viewer" : req.RoleName;
    var role = await db.Roles.FirstOrDefaultAsync(r => r.Name == roleName, ct);
    if (role is not null)
    {
        db.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = role.Id });
    }

    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "UserCreated", "User", user.Id.ToString(), new { user.Username, roleName }, ct: ct);

    return Results.Created($"/api/users/{user.Id}", new { user.Id, user.Username, user.DisplayName, user.AuthProvider, role = roleName });
})
.RequireAuthorization("Admin")
.WithTags("Admin");

// --- Calendars & Holidays ---
api.MapGet("/calendars", async (SchedulerDbContext db, CancellationToken ct) =>
{
    var calendars = await db.Calendars
        .AsNoTracking()
        .Include(c => c.Holidays)
        .OrderBy(c => c.Code)
        .Select(c => new
        {
            c.Id,
            c.Code,
            c.Name,
            c.Description,
            c.TimeZoneId,
            c.IsActive,
            HolidayCount = c.Holidays.Count,
            Holidays = c.Holidays.OrderBy(h => h.HolidayDate).Select(h => new { h.Id, h.HolidayDate, h.Name }).ToList()
        })
        .ToListAsync(ct);

    return Results.Ok(calendars);
})
.RequireAuthorization("Authenticated")
.WithTags("Calendars");

api.MapPost("/calendars", async ([FromBody] CreateCalendarRequest req, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var cal = new Calendar
    {
        Id = Guid.NewGuid(),
        Code = req.Code.ToUpperInvariant(),
        Name = req.Name,
        Description = req.Description ?? string.Empty,
        TimeZoneId = string.IsNullOrWhiteSpace(req.TimeZoneId) ? "UTC" : req.TimeZoneId,
        IsActive = true,
        CreatedAtUtc = DateTime.UtcNow
    };
    db.Calendars.Add(cal);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "CalendarCreated", "Calendar", cal.Id.ToString(), new { cal.Code }, ct: ct);
    return Results.Created($"/api/calendars/{cal.Id}", cal);
})
.RequireAuthorization("Admin")
.WithTags("Calendars");

api.MapPut("/calendars/{id:guid}", async (Guid id, [FromBody] UpdateCalendarRequest req, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var cal = await db.Calendars.FirstOrDefaultAsync(c => c.Id == id, ct);
    if (cal is null) return Results.NotFound();

    cal.Name = req.Name;
    cal.Description = req.Description ?? string.Empty;
    cal.TimeZoneId = string.IsNullOrWhiteSpace(req.TimeZoneId) ? "UTC" : req.TimeZoneId;
    if (req.IsActive.HasValue) cal.IsActive = req.IsActive.Value;

    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "CalendarUpdated", "Calendar", cal.Id.ToString(), new { cal.Code, cal.Name }, ct: ct);
    return Results.Ok(new { cal.Id, cal.Code, cal.Name, cal.Description, cal.TimeZoneId, cal.IsActive });
})
.RequireAuthorization("Admin")
.WithTags("Calendars");

api.MapDelete("/calendars/{id:guid}", async (Guid id, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var cal = await db.Calendars.FirstOrDefaultAsync(c => c.Id == id, ct);
    if (cal is null) return Results.NotFound();

    db.Calendars.Remove(cal);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "CalendarDeleted", "Calendar", id.ToString(), ct: ct);
    return Results.NoContent();
})
.RequireAuthorization("Admin")
.WithTags("Calendars");

api.MapPost("/calendars/{id:guid}/holidays", async (Guid id, [FromBody] AddHolidayRequest req, SchedulerDbContext db, CancellationToken ct) =>
{
    var exists = await db.Calendars.AnyAsync(c => c.Id == id, ct);
    if (!exists) return Results.NotFound();

    var holiday = new CalendarHoliday
    {
        Id = Guid.NewGuid(),
        CalendarId = id,
        HolidayDate = req.HolidayDate,
        Name = req.Name
    };
    db.CalendarHolidays.Add(holiday);
    await db.SaveChangesAsync(ct);
    return Results.Created($"/api/calendars/{id}/holidays/{holiday.Id}", new { holiday.Id, holiday.HolidayDate, holiday.Name });
})
.RequireAuthorization("Admin")
.WithTags("Calendars");

api.MapPut("/calendars/{id:guid}/holidays/{holidayId:guid}", async (Guid id, Guid holidayId, [FromBody] AddHolidayRequest req, SchedulerDbContext db, CancellationToken ct) =>
{
    var holiday = await db.CalendarHolidays.FirstOrDefaultAsync(h => h.CalendarId == id && h.Id == holidayId, ct);
    if (holiday is null) return Results.NotFound();

    holiday.HolidayDate = req.HolidayDate;
    holiday.Name = req.Name;
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { holiday.Id, holiday.HolidayDate, holiday.Name });
})
.RequireAuthorization("Admin")
.WithTags("Calendars");

api.MapDelete("/calendars/{id:guid}/holidays/{holidayId:guid}", async (Guid id, Guid holidayId, SchedulerDbContext db, CancellationToken ct) =>
{
    var holiday = await db.CalendarHolidays.FirstOrDefaultAsync(h => h.CalendarId == id && h.Id == holidayId, ct);
    if (holiday is null) return Results.NotFound();
    db.CalendarHolidays.Remove(holiday);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
})
.RequireAuthorization("Admin")
.WithTags("Calendars");

// --- Secrets (Admin only; encrypted at rest; never returned in plaintext) ---
api.MapGet("/secrets", async (SchedulerDbContext db, CancellationToken ct) =>
{
    var list = await db.Secrets
        .AsNoTracking()
        .OrderBy(s => s.Key)
        .Select(s => new { s.Id, s.Key, s.Description, Value = "••••••••", s.CreatedAtUtc, s.UpdatedAtUtc })
        .ToListAsync(ct);
    return Results.Ok(list);
})
.RequireAuthorization("Admin")
.WithTags("Security");

api.MapPost("/secrets", async ([FromBody] UpsertSecretRequest req, SchedulerDbContext db, EncryptionService encryption, AuditLogService audit, CancellationToken ct) =>
{
    var now = DateTime.UtcNow;
    var secret = await db.Secrets.FirstOrDefaultAsync(s => s.Key == req.Key, ct);
    if (secret is null)
    {
        secret = new SecretEntry { Id = Guid.NewGuid(), Key = req.Key, CreatedAtUtc = now };
        db.Secrets.Add(secret);
    }

    secret.Description = req.Description ?? string.Empty;
    secret.EncryptedValue = encryption.Encrypt(req.Value);
    secret.UpdatedAtUtc = now;

    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "SecretUpserted", "Secret", secret.Id.ToString(), new { secret.Key }, ct: ct);
    return Results.Ok(new { secret.Id, secret.Key, secret.Description, Value = "••••••••", secret.UpdatedAtUtc });
})
.RequireAuthorization("Admin")
.WithTags("Security");

api.MapDelete("/secrets/{id:guid}", async (Guid id, SchedulerDbContext db, CancellationToken ct) =>
{
    var secret = await db.Secrets.FirstOrDefaultAsync(s => s.Id == id, ct);
    if (secret is null) return Results.NotFound();
    db.Secrets.Remove(secret);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
})
.RequireAuthorization("Admin")
.WithTags("Security");

// --- PGP Keys (Admin only; encrypted at rest) ---
api.MapGet("/pgp-keys", async (SchedulerDbContext db, CancellationToken ct) =>
{
    var keys = await db.PgpKeys
        .AsNoTracking()
        .OrderBy(k => k.Name)
        .Select(k => new { k.Id, k.Name, k.Fingerprint, k.KeyType, k.CreatedAtUtc })
        .ToListAsync(ct);
    return Results.Ok(keys);
})
.RequireAuthorization("Admin")
.WithTags("Security");

api.MapPost("/pgp-keys", async ([FromBody] ImportPgpKeyRequest req, SchedulerDbContext db, EncryptionService encryption, AuditLogService audit, CancellationToken ct) =>
{
    var key = new PgpKey
    {
        Id = Guid.NewGuid(),
        Name = req.Name,
        Fingerprint = req.Fingerprint ?? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(req.KeyMaterial)))[..16],
        KeyType = string.IsNullOrWhiteSpace(req.KeyType) ? "Public" : req.KeyType,
        EncryptedKeyMaterial = encryption.Encrypt(req.KeyMaterial),
        CreatedAtUtc = DateTime.UtcNow
    };
    db.PgpKeys.Add(key);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "PgpKeyImported", "PgpKey", key.Id.ToString(), new { key.Name, key.KeyType }, ct: ct);
    return Results.Created($"/api/pgp-keys/{key.Id}", new { key.Id, key.Name, key.Fingerprint, key.KeyType, key.CreatedAtUtc });
})
.RequireAuthorization("Admin")
.WithTags("Security");

api.MapDelete("/pgp-keys/{id:guid}", async (Guid id, SchedulerDbContext db, CancellationToken ct) =>
{
    var key = await db.PgpKeys.FirstOrDefaultAsync(k => k.Id == id, ct);
    if (key is null) return Results.NotFound();
    db.PgpKeys.Remove(key);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
})
.RequireAuthorization("Admin")
.WithTags("Security");

// --- Connections (encrypted at rest; strict DB provider allowlist + Test Connection) ---
api.MapGet("/connections", async (SchedulerDbContext db, CancellationToken ct) =>
{
    var list = await db.Connections
        .AsNoTracking()
        .OrderBy(c => c.Name)
        .Select(c => new { c.Id, c.Name, c.ConnectionType, c.CreatedAtUtc, c.UpdatedAtUtc })
        .ToListAsync(ct);
    return Results.Ok(list);
})
.RequireAuthorization("Authenticated")
.WithTags("Connections");

api.MapPost("/connections", async ([FromBody] CreateConnectionRequest req, SchedulerDbContext db, EncryptionService encryption, AuditLogService audit, CancellationToken ct) =>
{
    if (req.ConnectionType.StartsWith("db:", StringComparison.OrdinalIgnoreCase))
    {
        var provider = req.ConnectionType[3..];
        if (!DbConnectionFactory.SupportedProviders.Contains(provider))
        {
            return Results.Problem(
                title: "Unsupported database provider",
                detail: "Strictly allowed DB providers: SqlServer, MySql, PostgreSql, Oracle.",
                statusCode: StatusCodes.Status400BadRequest);
        }
    }

    var now = DateTime.UtcNow;
    var conn = new Connection
    {
        Id = Guid.NewGuid(),
        Name = req.Name,
        ConnectionType = req.ConnectionType,
        EncryptedConfig = encryption.Encrypt(req.ConfigJson),
        CreatedAtUtc = now,
        UpdatedAtUtc = now
    };
    db.Connections.Add(conn);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "ConnectionCreated", "Connection", conn.Id.ToString(), new { conn.Name, conn.ConnectionType }, ct: ct);
    return Results.Created($"/api/connections/{conn.Id}", new { conn.Id, conn.Name, conn.ConnectionType, conn.CreatedAtUtc });
})
.RequireAuthorization("Operator")
.WithTags("Connections");

api.MapPost("/connections/test", async ([FromBody] TestConnectionRequest req, ConnectionTesterService tester, CancellationToken ct) =>
{
    var result = await tester.TestAsync(req.ConnectionType, req.ConfigJson, ct);
    return Results.Ok(result);
})
.RequireAuthorization("Operator")
.WithTags("Connections");

api.MapPost("/connections/{id:guid}/test", async (Guid id, SchedulerDbContext db, EncryptionService encryption, ConnectionTesterService tester, CancellationToken ct) =>
{
    var conn = await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
    if (conn is null) return Results.NotFound();

    var configJson = encryption.Decrypt(conn.EncryptedConfig);
    var result = await tester.TestAsync(conn.ConnectionType, configJson, ct);
    return Results.Ok(result);
})
.RequireAuthorization("Operator")
.WithTags("Connections");

api.MapDelete("/connections/{id:guid}", async (Guid id, SchedulerDbContext db, CancellationToken ct) =>
{
    var conn = await db.Connections.FirstOrDefaultAsync(c => c.Id == id, ct);
    if (conn is null) return Results.NotFound();
    db.Connections.Remove(conn);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
})
.RequireAuthorization("Operator")
.WithTags("Connections");

// --- Rulesets ---
api.MapGet("/rulesets", async (SchedulerDbContext db, CancellationToken ct) =>
    Results.Ok(await db.RuleSets.AsNoTracking().OrderBy(r => r.Name).ToListAsync(ct)))
    .RequireAuthorization("Authenticated")
    .WithTags("Rules");

api.MapPost("/rulesets", async ([FromBody] CreateRuleSetRequest req, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var (valid, err) = RulesStepExecutor.ValidateRulesJson(req.RulesJson);
    if (!valid)
    {
        return Results.Problem(title: "Invalid ruleset JSON", detail: err, statusCode: StatusCodes.Status400BadRequest);
    }

    var now = DateTime.UtcNow;
    var ruleSet = new RuleSet
    {
        Id = Guid.NewGuid(),
        Name = req.Name,
        Description = req.Description ?? string.Empty,
        RulesJson = req.RulesJson,
        CreatedAtUtc = now,
        UpdatedAtUtc = now
    };
    db.RuleSets.Add(ruleSet);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "RuleSetCreated", "RuleSet", ruleSet.Id.ToString(), new { ruleSet.Name }, ct: ct);
    return Results.Created($"/api/rulesets/{ruleSet.Id}", ruleSet);
})
.RequireAuthorization("Operator")
.WithTags("Rules");

api.MapDelete("/rulesets/{id:guid}", async (Guid id, SchedulerDbContext db, CancellationToken ct) =>
{
    var rs = await db.RuleSets.FirstOrDefaultAsync(r => r.Id == id, ct);
    if (rs is null) return Results.NotFound();
    db.RuleSets.Remove(rs);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
})
.RequireAuthorization("Operator")
.WithTags("Rules");

api.MapPost("/rulesets/validate", ([FromBody] ValidateRulesRequest req) =>
{
    var (isValid, error) = RulesStepExecutor.ValidateRulesJson(req.RulesJson);
    return Results.Ok(new { isValid, error });
})
.RequireAuthorization("Operator")
.WithTags("Rules");

// --- ETL Format Guesser ---
api.MapPost("/etl/guess-format", async ([FromBody] GuessFormatRequest req, LocalLlmFormatAssistant assistant, CancellationToken ct) =>
{
    var result = await assistant.AssistAsync(req.SampleText, req.LocalLlmEndpoint, req.Model, ct);
    return Results.Ok(result);
})
.RequireAuthorization("Operator")
.WithTags("ETL");

// --- Formula Preview ---
api.MapPost("/formulas/preview", async ([FromBody] FormulaPreviewRequest req, SchedulerDbContext db, CancellationToken ct) =>
{
    var calendars = await db.Calendars.AsNoTracking().Include(c => c.Holidays).ToListAsync(ct);
    var registry = new CalendarRegistry(
        calendars.Select(c => new BusinessCalendar(c.Code, c.Name, c.Holidays.Select(h => h.HolidayDate))),
        req.CalendarCode ?? calendars.FirstOrDefault()?.Code);
    var evaluator = new FormulaEvaluator(registry);
    var refDate = req.ReferenceDate ?? DateOnly.FromDateTime(DateTime.UtcNow);

    try
    {
        var value = evaluator.Evaluate(req.Expression, refDate);
        return Results.Ok(new { expression = req.Expression, type = value.Type.ToString(), value = value.AsString() });
    }
    catch (FormulaEvaluationException ex)
    {
        return Results.Problem(title: "Formula evaluation error", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
    }
})
.RequireAuthorization("Operator")
.WithTags("Formulas");

// --- Audit Logs (Admin only) ---
api.MapGet("/audit-logs", async (SchedulerDbContext db, CancellationToken ct) =>
    Results.Ok(await db.AuditLogs.AsNoTracking().OrderByDescending(a => a.TimestampUtc).Take(200).ToListAsync(ct)))
    .RequireAuthorization("Admin")
    .WithTags("Admin");

// --- Agents & Prefixed Environments ---
api.MapGet("/agents", async (SchedulerDbContext db, CancellationToken ct) =>
    Results.Ok(await db.Agents.AsNoTracking().OrderBy(a => a.Name).ToListAsync(ct)))
    .RequireAuthorization("Authenticated")
    .WithTags("Agents");

api.MapPost("/agents", async ([FromBody] CreateAgentRequest req, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Name))
    {
        return Results.Problem(title: "Agent name required", detail: "Name cannot be empty.", statusCode: StatusCodes.Status400BadRequest);
    }

    if (await db.Agents.AnyAsync(a => a.Name == req.Name, ct))
    {
        return Results.Problem(title: "Agent already exists", detail: $"Agent '{req.Name}' already exists.", statusCode: StatusCodes.Status409Conflict);
    }

    var now = DateTime.UtcNow;
    var agent = new Agent
    {
        Id = Guid.NewGuid(),
        Name = req.Name.Trim(),
        HostName = string.IsNullOrWhiteSpace(req.HostName) ? req.Name.Trim() : req.HostName.Trim(),
        OsPlatform = string.IsNullOrWhiteSpace(req.OsPlatform) ? "Linux" : req.OsPlatform,
        Architecture = string.IsNullOrWhiteSpace(req.Architecture) ? "X64" : req.Architecture,
        IsCoLocated = req.IsCoLocated,
        Status = "Offline",
        QueuesJson = JsonSerializer.Serialize(req.Queues is { Count: > 0 } ? req.Queues : ["default"]),
        CapabilitiesJson = JsonSerializer.Serialize(new { supportedStepTypes = req.SupportedStepTypes ?? [] }),
        RegisteredAtUtc = now
    };

    db.Agents.Add(agent);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "AgentAdded", "Agent", agent.Id.ToString(), new { agent.Name, agent.OsPlatform, agent.Architecture }, ct: ct);

    return Results.Created($"/api/agents/{agent.Id}", agent);
})
.RequireAuthorization("Admin")
.WithTags("Agents");

api.MapPost("/agents/register", async ([FromBody] AgentRegistrationRequest req, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var now = DateTime.UtcNow;
    var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == req.AgentId || a.Name == req.Name, ct);
    if (agent is null)
    {
        agent = new Agent
        {
            Id = req.AgentId == Guid.Empty ? Guid.NewGuid() : req.AgentId,
            Name = req.Name,
            RegisteredAtUtc = now
        };
        db.Agents.Add(agent);
    }

    agent.HostName = req.HostName;
    agent.OsPlatform = req.Capabilities.OsPlatform;
    agent.Architecture = req.Capabilities.Architecture;
    agent.IsCoLocated = req.IsCoLocated;
    agent.Status = "Online";
    agent.CapabilitiesJson = JsonSerializer.Serialize(req.Capabilities);
    agent.QueuesJson = JsonSerializer.Serialize(req.Queues);
    agent.LastHeartbeatUtc = now;

    await db.SaveChangesAsync(ct);
    await audit.RecordAsync(agent.Name, "AgentRegistered", "Agent", agent.Id.ToString(), new { agent.HostName, agent.OsPlatform, agent.Architecture }, ct: ct);

    return Results.Ok(agent);
})
.AllowAnonymous()
.WithTags("Agents");

api.MapPost("/agents/{id:guid}/heartbeat", async (Guid id, [FromBody] AgentHeartbeatMessage hb, SchedulerDbContext db, CancellationToken ct) =>
{
    var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);
    if (agent is null) return Results.NotFound();

    agent.LastHeartbeatUtc = hb.TimestampUtc;
    agent.ActiveSteps = hb.ActiveSteps;
    if (agent.Status != "Draining") agent.Status = hb.Status;
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { agent.Id, agent.Status, agent.ActiveSteps, agent.LastHeartbeatUtc });
})
.AllowAnonymous()
.WithTags("Agents");

api.MapPost("/agents/{id:guid}/drain", async (Guid id, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);
    if (agent is null) return Results.NotFound();

    agent.Status = "Draining";
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "AgentDrained", "Agent", agent.Id.ToString(), ct: ct);
    return Results.Ok(new { agent.Id, agent.Status });
})
.RequireAuthorization("Admin")
.WithTags("Agents");

api.MapPost("/agents/{id:guid}/activate", async (Guid id, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);
    if (agent is null) return Results.NotFound();

    agent.Status = "Online";
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "AgentActivated", "Agent", agent.Id.ToString(), ct: ct);
    return Results.Ok(new { agent.Id, agent.Status });
})
.RequireAuthorization("Admin")
.WithTags("Agents");

api.MapDelete("/agents/{id:guid}", async (Guid id, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);
    if (agent is null) return Results.NotFound();

    var envs = await db.AgentEnvironments.Where(e => e.AgentId == id).ToListAsync(ct);
    db.AgentEnvironments.RemoveRange(envs);
    db.Agents.Remove(agent);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "AgentDeleted", "Agent", id.ToString(), ct: ct);
    return Results.NoContent();
})
.RequireAuthorization("Admin")
.WithTags("Agents");

api.MapGet("/environments", async (SchedulerDbContext db, CancellationToken ct) =>
    Results.Ok(await db.AgentEnvironments.AsNoTracking().OrderBy(e => e.DisplayName).ToListAsync(ct)))
    .RequireAuthorization("Authenticated")
    .WithTags("Agents");

api.MapGet("/agents/{id:guid}/environments", async (Guid id, SchedulerDbContext db, CancellationToken ct) =>
    Results.Ok(await db.AgentEnvironments.AsNoTracking().Where(e => e.AgentId == id).OrderBy(e => e.DisplayName).ToListAsync(ct)))
    .RequireAuthorization("Authenticated")
    .WithTags("Agents");

api.MapPost("/agents/{id:guid}/provision", async (Guid id, [FromBody] ProvisioningRequest req, SchedulerDbContext db, EnvironmentProvisioner provisioner, AuditLogService audit, CancellationToken ct) =>
{
    var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
    if (agent is null)
    {
        return Results.Problem(title: "Agent not found", detail: $"Agent '{id}' does not exist.", statusCode: StatusCodes.Status404NotFound);
    }

    var envName = req.WorkspaceName.Trim();
    var displayName = $"{agent.Name} / {envName}";
    var workspacesRoot = Path.Combine(AppContext.BaseDirectory, "agent-workspaces", id.ToString("N"));
    var result = await provisioner.ProvisionAsync(workspacesRoot, req, timeoutSeconds: 180, ct);

    var env = await db.AgentEnvironments.FirstOrDefaultAsync(e => e.AgentId == id && e.Name == envName, ct);
    if (env is null)
    {
        env = new AgentEnvironment
        {
            Id = Guid.NewGuid(),
            AgentId = id,
            AgentName = agent.Name,
            Name = envName,
            CreatedAtUtc = DateTime.UtcNow
        };
        db.AgentEnvironments.Add(env);
    }

    env.AgentName = agent.Name;
    env.DisplayName = displayName;
    env.Runtime = req.Runtime;
    env.Version = req.Version;
    env.WorkspacePath = result.WorkspacePath;
    env.Status = result.Success ? "Ready" : "Failed";
    env.DiagnosticsJson = JsonSerializer.Serialize(result.Diagnostics);

    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "EnvironmentProvisioned", "AgentEnvironment", env.Id.ToString(), new { displayName, req.Runtime, result.Success }, ct: ct);

    return Results.Ok(new
    {
        result.Success,
        result.Runtime,
        result.WorkspacePath,
        result.StdOut,
        result.StdErr,
        result.Diagnostics,
        result.ErrorMessage,
        Environment = env
    });
})
.RequireAuthorization("Admin")
.WithTags("Agents");

// --- Workflows & Schedules ---
api.MapGet("/workflows", async ([FromQuery] bool includeArchived, [FromQuery] string? folder, [FromQuery] string? tag, SchedulerDbContext db, CancellationToken ct) =>
{
    var query = db.Workflows
        .AsNoTracking()
        .Include(w => w.Steps)
        .Include(w => w.Dependencies)
        .AsQueryable();

    if (!includeArchived)
    {
        query = query.Where(w => !w.IsArchived);
    }

    if (!string.IsNullOrWhiteSpace(folder))
    {
        query = query.Where(w => w.FolderPath.StartsWith(folder));
    }

    if (!string.IsNullOrWhiteSpace(tag))
    {
        query = query.Where(w => w.TagsJson.Contains(tag));
    }

    var workflows = await query
        .OrderBy(w => w.Key)
        .ThenByDescending(w => w.Version)
        .Select(w => new
        {
            w.Id,
            w.Key,
            w.Name,
            w.Description,
            w.Version,
            w.IsActive,
            w.IsHeld,
            w.SlaDeadlineTime,
            w.SlaTimeZoneId,
            w.SlaMaxDurationMinutes,
            w.SlaWarningPercent,
            w.FolderPath,
            w.TagsJson,
            w.IsArchived,
            w.VariablesJson,
            Steps = w.Steps.OrderBy(s => s.StepKey).Select(s => new
            {
                s.Id,
                s.StepKey,
                s.Name,
                s.StepType,
                s.JoinCondition,
                s.OnFailure,
                s.TimeoutSeconds,
                s.IsSoftDisabled,
                s.Priority,
                s.RetryPolicyJson,
                s.RequiredResourcesJson,
                s.SuccessExitCodes,
                s.LogMatchPattern,
                s.LogMatchIndicatesFailure,
                s.PreconditionExpression,
                s.PositionX,
                s.PositionY,
                s.InputsJson,
                s.OutputsJson,
                s.TargetSelectorJson
            }),
            Dependencies = w.Dependencies.Select(d => new { d.StepId, d.DependsOnStepId, d.Condition })
        })
        .ToListAsync(ct);

    return Results.Ok(workflows);
})
.RequireAuthorization("Authenticated")
.WithTags("Workflows");

api.MapPost("/workflows", async ([FromBody] CreateWorkflowRequest request, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var nodes = request.Steps.Select(s => new DagNode(s.StepKey, ParseJoinCondition(s.JoinCondition))).ToList();
    var edges = request.Dependencies.Select(d => new DagEdge(d.DependsOnStepKey, d.StepKey, ParseDependencyCondition(d.Condition))).ToList();

    var validation = DagValidator.Validate(new DagDefinition(nodes, edges));
    if (!validation.IsValid)
    {
        return Results.Problem(title: "Invalid workflow DAG", detail: string.Join(" ", validation.Errors), statusCode: StatusCodes.Status400BadRequest);
    }

    var now = DateTime.UtcNow;
    var nextVersion = (await db.Workflows.Where(w => w.Key == request.Key).MaxAsync(w => (int?)w.Version, ct) ?? 0) + 1;

    var workflow = BuildWorkflowEntity(request.Key, request.Name, request.Description, request.VariablesJson, nextVersion, request.Steps, request.Dependencies, now);
    workflow.SlaDeadlineTime = request.SlaDeadlineTime;
    workflow.SlaTimeZoneId = string.IsNullOrWhiteSpace(request.SlaTimeZoneId) ? "UTC" : request.SlaTimeZoneId;
    workflow.SlaMaxDurationMinutes = request.SlaMaxDurationMinutes;
    workflow.SlaWarningPercent = request.SlaWarningPercent ?? 80;
    workflow.FolderPath = string.IsNullOrWhiteSpace(request.FolderPath) ? "/" : request.FolderPath;
    workflow.TagsJson = string.IsNullOrWhiteSpace(request.TagsJson) ? "[]" : request.TagsJson;
    db.Workflows.Add(workflow);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "WorkflowCreated", "Workflow", workflow.Id.ToString(), new { workflow.Key, workflow.Version }, ct: ct);

    return Results.Created($"/api/workflows/{workflow.Id}", new { workflow.Id, workflow.Key, workflow.Version, topologicalOrder = validation.TopologicalOrder });
})
.RequireAuthorization("Operator")
.WithTags("Workflows");

api.MapPut("/workflows/{id:guid}", async (Guid id, [FromBody] UpdateWorkflowRequest request, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var existing = await db.Workflows
        .Include(w => w.Steps)
        .Include(w => w.Dependencies)
        .FirstOrDefaultAsync(w => w.Id == id, ct);

    if (existing is null)
    {
        return Results.NotFound();
    }

    var nodes = request.Steps.Select(s => new DagNode(s.StepKey, ParseJoinCondition(s.JoinCondition))).ToList();
    var edges = request.Dependencies.Select(d => new DagEdge(d.DependsOnStepKey, d.StepKey, ParseDependencyCondition(d.Condition))).ToList();

    var validation = DagValidator.Validate(new DagDefinition(nodes, edges));
    if (!validation.IsValid)
    {
        return Results.Problem(title: "Invalid workflow DAG", detail: string.Join(" ", validation.Errors), statusCode: StatusCodes.Status400BadRequest);
    }

    var now = DateTime.UtcNow;
    if (request.SaveAsNewVersion)
    {
        var nextVersion = (await db.Workflows.Where(w => w.Key == existing.Key).MaxAsync(w => (int?)w.Version, ct) ?? 0) + 1;
        var clone = BuildWorkflowEntity(existing.Key, request.Name, request.Description, request.VariablesJson, nextVersion, request.Steps, request.Dependencies, now);
        clone.SlaDeadlineTime = request.SlaDeadlineTime ?? existing.SlaDeadlineTime;
        clone.SlaTimeZoneId = string.IsNullOrWhiteSpace(request.SlaTimeZoneId) ? existing.SlaTimeZoneId : request.SlaTimeZoneId;
        clone.SlaMaxDurationMinutes = request.SlaMaxDurationMinutes ?? existing.SlaMaxDurationMinutes;
        clone.SlaWarningPercent = request.SlaWarningPercent ?? existing.SlaWarningPercent;
        clone.FolderPath = string.IsNullOrWhiteSpace(request.FolderPath) ? existing.FolderPath : request.FolderPath;
        clone.TagsJson = string.IsNullOrWhiteSpace(request.TagsJson) ? existing.TagsJson : request.TagsJson;
        db.Workflows.Add(clone);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync("api", "WorkflowVersionCreated", "Workflow", clone.Id.ToString(), new { clone.Key, clone.Version }, ct: ct);
        return Results.Created($"/api/workflows/{clone.Id}", new { clone.Id, clone.Key, clone.Version, topologicalOrder = validation.TopologicalOrder });
    }

    existing.Name = request.Name;
    existing.Description = request.Description ?? string.Empty;
    existing.VariablesJson = request.VariablesJson ?? "[]";
    existing.SlaDeadlineTime = request.SlaDeadlineTime;
    if (!string.IsNullOrWhiteSpace(request.SlaTimeZoneId)) existing.SlaTimeZoneId = request.SlaTimeZoneId;
    existing.SlaMaxDurationMinutes = request.SlaMaxDurationMinutes;
    if (request.SlaWarningPercent.HasValue) existing.SlaWarningPercent = request.SlaWarningPercent.Value;
    if (!string.IsNullOrWhiteSpace(request.FolderPath)) existing.FolderPath = request.FolderPath;
    if (!string.IsNullOrWhiteSpace(request.TagsJson)) existing.TagsJson = request.TagsJson;
    existing.UpdatedAtUtc = now;

    db.StepDependencies.RemoveRange(existing.Dependencies);
    db.WorkflowSteps.RemoveRange(existing.Steps);
    await db.SaveChangesAsync(ct);

    var stepsByKey = new Dictionary<string, WorkflowStep>(StringComparer.Ordinal);
    foreach (var s in request.Steps)
    {
        var step = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowId = existing.Id,
            StepKey = s.StepKey,
            Name = s.Name ?? s.StepKey,
            StepType = s.StepType ?? "echo",
            TargetSelectorJson = s.TargetSelectorJson ?? "{}",
            InputsJson = s.InputsJson ?? "{}",
            OutputsJson = s.OutputsJson ?? "{}",
            RetryPolicyJson = s.RetryPolicyJson ?? "{}",
            TimeoutSeconds = s.TimeoutSeconds ?? 300,
            OnFailure = s.OnFailure ?? "abort",
            JoinCondition = s.JoinCondition ?? "all_succeeded",
            IsSoftDisabled = s.IsSoftDisabled,
            Priority = s.Priority ?? 50,
            RequiredResourcesJson = s.RequiredResourcesJson ?? "{}",
            SuccessExitCodes = s.SuccessExitCodes,
            LogMatchPattern = s.LogMatchPattern,
            LogMatchIndicatesFailure = s.LogMatchIndicatesFailure,
            PreconditionExpression = s.PreconditionExpression,
            PositionX = s.PositionX,
            PositionY = s.PositionY
        };
        stepsByKey[step.StepKey] = step;
        db.WorkflowSteps.Add(step);
    }

    foreach (var d in request.Dependencies)
    {
        db.StepDependencies.Add(new StepDependency
        {
            Id = Guid.NewGuid(),
            WorkflowId = existing.Id,
            StepId = stepsByKey[d.StepKey].Id,
            DependsOnStepId = stepsByKey[d.DependsOnStepKey].Id,
            Condition = d.Condition ?? "on_success"
        });
    }

    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "WorkflowUpdated", "Workflow", existing.Id.ToString(), new { existing.Key, existing.Version }, ct: ct);

    return Results.Ok(new { existing.Id, existing.Key, existing.Version, topologicalOrder = validation.TopologicalOrder });
})
.RequireAuthorization("Operator")
.WithTags("Workflows");

api.MapDelete("/workflows/{id:guid}", async (Guid id, [FromQuery] bool permanent, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var wf = await db.Workflows.Include(w => w.Dependencies).Include(w => w.Steps).FirstOrDefaultAsync(w => w.Id == id, ct);
    if (wf is null) return Results.NotFound();

    if (permanent)
    {
        db.StepDependencies.RemoveRange(wf.Dependencies);
        db.WorkflowSteps.RemoveRange(wf.Steps);
        db.Workflows.Remove(wf);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync("api", "WorkflowDeletedPermanently", "Workflow", id.ToString(), ct: ct);
    }
    else
    {
        wf.IsArchived = true;
        wf.IsActive = false;
        wf.DeletedAtUtc = DateTime.UtcNow;
        wf.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync("api", "WorkflowArchived", "Workflow", id.ToString(), ct: ct);
    }

    return Results.NoContent();
})
.RequireAuthorization("Operator")
.WithTags("Workflows");

api.MapGet("/workflows/{id:guid}/schedules", async (Guid id, SchedulerDbContext db, CancellationToken ct) =>
    Results.Ok(await db.WorkflowSchedules.AsNoTracking().Where(s => s.WorkflowId == id).OrderBy(s => s.Name).ToListAsync(ct)))
    .RequireAuthorization("Authenticated")
    .WithTags("Schedules");

api.MapPost("/workflows/{id:guid}/schedules", async (Guid id, [FromBody] CreateScheduleRequest req, SchedulerDbContext db, AuditLogService audit, CancellationToken ct) =>
{
    var calendars = await db.Calendars.AsNoTracking().Include(c => c.Holidays).ToListAsync(ct);
    var registry = new CalendarRegistry(calendars.Select(c => new BusinessCalendar(c.Code, c.Name, c.Holidays.Select(h => h.HolidayDate))));
    var nextRun = SchedulerBackgroundService.ComputeNextRun(req.TriggerType, req.ConfigJson, registry, DateTime.UtcNow);

    var schedule = new WorkflowSchedule
    {
        Id = Guid.NewGuid(),
        WorkflowId = id,
        Name = req.Name,
        TriggerType = req.TriggerType,
        ConfigJson = req.ConfigJson,
        OverlapPolicy = string.IsNullOrWhiteSpace(req.OverlapPolicy) ? "skip" : req.OverlapPolicy,
        IsEnabled = req.IsEnabled ?? true,
        RunLastMissed = req.RunLastMissed ?? false,
        NextRunUtc = nextRun,
        CreatedAtUtc = DateTime.UtcNow
    };
    db.WorkflowSchedules.Add(schedule);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync("api", "ScheduleCreated", "WorkflowSchedule", schedule.Id.ToString(), new { schedule.Name, schedule.TriggerType }, ct: ct);
    return Results.Created($"/api/schedules/{schedule.Id}", schedule);
})
.RequireAuthorization("Operator")
.WithTags("Schedules");

api.MapDelete("/schedules/{id:guid}", async (Guid id, SchedulerDbContext db, CancellationToken ct) =>
{
    var schedule = await db.WorkflowSchedules.FirstOrDefaultAsync(s => s.Id == id, ct);
    if (schedule is null) return Results.NotFound();
    db.WorkflowSchedules.Remove(schedule);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
})
.RequireAuthorization("Operator")
.WithTags("Schedules");

// --- Runs & Receipts & Chunked Log Reassembly ---
api.MapPost("/workflows/{id:guid}/runs", async (Guid id, [FromBody] TriggerRunRequest? request, WorkflowOrchestrator orchestrator, AuditLogService audit, CancellationToken ct) =>
{
    try
    {
        var run = await orchestrator.StartRunAsync(id, "Manual", request?.TriggeredBy ?? "api", null, request?.Parameters, request?.IgnoreHold ?? false, ct: ct);
        await audit.RecordAsync(request?.TriggeredBy ?? "api", "WorkflowTriggered", "WorkflowRun", run.Id.ToString(), new { workflowId = id }, ct: ct);
        return Results.Created($"/api/runs/{run.Id}", new { run.Id, run.WorkflowId, run.Status, run.QueuedAtUtc, run.SlaDeadlineUtc, run.SlaStatus });
    }
    catch (KeyNotFoundException ex)
    {
        return Results.Problem(title: "Workflow not found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
    }
    catch (InvalidOperationException ex)
    {
        return Results.Problem(title: "Workflow is held", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
    }
})
.RequireAuthorization("Operator")
.WithTags("Runs");

api.MapGet("/runs", async (SchedulerDbContext db, CancellationToken ct) =>
{
    var workflows = await db.Workflows.AsNoTracking().ToDictionaryAsync(w => w.Id, w => new { w.Key, w.Name }, ct);
    var rawRuns = await db.WorkflowRuns
        .AsNoTracking()
        .OrderByDescending(r => r.QueuedAtUtc)
        .Take(500)
        .ToListAsync(ct);

    var runs = rawRuns.Select(r =>
    {
        var wf = workflows.GetValueOrDefault(r.WorkflowId);
        return new
        {
            r.Id,
            r.WorkflowId,
            WorkflowKey = wf?.Key ?? r.WorkflowId.ToString(),
            WorkflowName = wf?.Name ?? "Unknown",
            r.WorkflowVersion,
            r.TriggerType,
            r.TriggeredBy,
            r.Status,
            r.SlaDeadlineUtc,
            r.SlaStatus,
            r.QueuedAtUtc,
            r.StartedAtUtc,
            r.CompletedAtUtc
        };
    }).ToList();

    return Results.Ok(runs);
})
.RequireAuthorization("Authenticated")
.WithTags("Runs");

api.MapGet("/runs/{id:guid}", async (Guid id, SchedulerDbContext db, CancellationToken ct) =>
{
    var run = await db.WorkflowRuns
        .AsNoTracking()
        .Include(r => r.StepRuns)
        .Where(r => r.Id == id)
        .Select(r => new
        {
            r.Id,
            r.WorkflowId,
            r.WorkflowVersion,
            r.TriggerType,
            r.TriggeredBy,
            r.Status,
            r.SlaDeadlineUtc,
            r.SlaStatus,
            r.VariablesSnapshotJson,
            r.QueuedAtUtc,
            r.StartedAtUtc,
            r.CompletedAtUtc,
            r.ErrorMessage,
            StepRuns = r.StepRuns
                .OrderBy(s => s.StepKey)
                .ThenBy(s => s.Attempt)
                .Select(s => new
                {
                    s.Id,
                    s.StepId,
                    s.StepKey,
                    s.AgentId,
                    s.Attempt,
                    s.Priority,
                    s.AssignedQueue,
                    s.Status,
                    s.ExitCode,
                    s.NextRetryAtUtc,
                    s.StartedAtUtc,
                    s.CompletedAtUtc,
                    s.ErrorMessage,
                    s.OutputsJson,
                    s.LogChunkCount,
                    s.LogComplete
                })
                .ToList()
        })
        .FirstOrDefaultAsync(ct);

    return run is null ? Results.NotFound() : Results.Ok(run);
})
.RequireAuthorization("Authenticated")
.WithTags("Runs");

api.MapPost("/runs/{runId:guid}/steps/{stepRunId:guid}/receipt", async (Guid runId, Guid stepRunId, [FromBody] StepReceiptMessage receipt, WorkflowOrchestrator orchestrator, CancellationToken ct) =>
{
    var normalized = receipt with { RunId = runId, StepRunId = stepRunId };
    try
    {
        var result = await orchestrator.ProcessReceiptAsync(normalized, ct);
        return Results.Ok(result);
    }
    catch (KeyNotFoundException ex)
    {
        return Results.Problem(title: "Run or step not found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
    }
})
.AllowAnonymous()
.WithTags("Runs");

api.MapPost("/runs/{runId:guid}/steps/{stepRunId:guid}/logs/chunks", async (
    Guid runId,
    Guid stepRunId,
    [FromQuery] int chunkIndex,
    [FromQuery] int totalChunks,
    [FromQuery] string sha256,
    [FromQuery] bool isFinal,
    HttpRequest request,
    SchedulerDbContext db,
    CancellationToken ct) =>
{
    if (chunkIndex < 0 || totalChunks <= 0 || chunkIndex >= totalChunks)
    {
        return Results.Problem(title: "Invalid chunk metadata", detail: "chunkIndex must be in [0, totalChunks).", statusCode: StatusCodes.Status400BadRequest);
    }

    using var ms = new MemoryStream();
    await request.Body.CopyToAsync(ms, ct);
    var data = ms.ToArray();

    if (data.Length > LogChunker.MaxChunkBytes)
    {
        return Results.Problem(title: "Chunk too large", detail: $"Chunk exceeds maximum size of {LogChunker.MaxChunkBytes} bytes.", statusCode: StatusCodes.Status413PayloadTooLarge);
    }

    var actualHash = LogChunker.ComputeSha256Hex(data);
    if (!string.Equals(actualHash, sha256, StringComparison.OrdinalIgnoreCase))
    {
        return Results.Problem(title: "Checksum mismatch", detail: $"Expected SHA-256 {sha256}, computed {actualHash}.", statusCode: StatusCodes.Status400BadRequest);
    }

    var existing = await db.StepLogChunks.FirstOrDefaultAsync(c => c.StepRunId == stepRunId && c.ChunkIndex == chunkIndex, ct);
    if (existing is null)
    {
        db.StepLogChunks.Add(new StepLogChunk
        {
            Id = Guid.NewGuid(),
            WorkflowRunId = runId,
            StepRunId = stepRunId,
            ChunkIndex = chunkIndex,
            TotalChunks = totalChunks,
            Sha256Checksum = actualHash,
            IsFinal = isFinal,
            ByteLength = data.Length,
            CompressedData = data,
            UploadedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
    }

    var receivedCount = await db.StepLogChunks.CountAsync(c => c.StepRunId == stepRunId, ct);
    var stepRun = await db.StepRuns.FirstOrDefaultAsync(s => s.Id == stepRunId, ct);
    if (stepRun is not null)
    {
        stepRun.LogChunkCount = receivedCount;
        stepRun.LogComplete = receivedCount >= totalChunks;
        await db.SaveChangesAsync(ct);
    }

    return Results.Ok(new { stepRunId, chunkIndex, receivedCount, totalChunks, duplicate = existing is not null });
})
.AllowAnonymous()
.WithTags("Logs");

api.MapGet("/runs/{runId:guid}/steps/{stepRunId:guid}/logs", async (Guid runId, Guid stepRunId, SchedulerDbContext db, CancellationToken ct) =>
{
    var chunks = await db.StepLogChunks
        .AsNoTracking()
        .Where(c => c.WorkflowRunId == runId && c.StepRunId == stepRunId)
        .OrderBy(c => c.ChunkIndex)
        .ToListAsync(ct);

    if (chunks.Count == 0)
    {
        return Results.Text(string.Empty, "text/plain", Encoding.UTF8);
    }

    try
    {
        var reassembled = LogChunker.ReassembleAndDecompress(
            chunks.Select(c => new LogChunkData(c.ChunkIndex, c.TotalChunks, c.Sha256Checksum, c.IsFinal, c.CompressedData)));
        return Results.Bytes(reassembled, "text/plain; charset=utf-8");
    }
    catch (InvalidDataException ex)
    {
        return Results.Problem(title: "Log reassembly incomplete or corrupted", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
    }
})
.RequireAuthorization("Authenticated")
.WithTags("Logs");

api.MapOperationsEndpoints();
api.MapScaleOpsEndpoints();
api.MapAuthoringEndpoints();

app.Lifetime.ApplicationStopped.Register(LogManager.Flush);
app.Run();

static Workflow BuildWorkflowEntity(
    string key,
    string name,
    string? description,
    string? variablesJson,
    int version,
    IReadOnlyList<CreateStepRequest> steps,
    IReadOnlyList<CreateDependencyRequest> dependencies,
    DateTime now)
{
    var workflow = new Workflow
    {
        Id = Guid.NewGuid(),
        Key = key,
        Name = name,
        Description = description ?? string.Empty,
        Version = version,
        IsActive = true,
        VariablesJson = variablesJson ?? "[]",
        CreatedBy = "api",
        CreatedAtUtc = now,
        UpdatedAtUtc = now
    };

    var stepsByKey = new Dictionary<string, WorkflowStep>(StringComparer.Ordinal);
    foreach (var s in steps)
    {
        var step = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflow.Id,
            StepKey = s.StepKey,
            Name = s.Name ?? s.StepKey,
            StepType = s.StepType ?? "echo",
            TargetSelectorJson = s.TargetSelectorJson ?? "{}",
            InputsJson = s.InputsJson ?? "{}",
            OutputsJson = s.OutputsJson ?? "{}",
            RetryPolicyJson = s.RetryPolicyJson ?? "{}",
            TimeoutSeconds = s.TimeoutSeconds ?? 300,
            OnFailure = s.OnFailure ?? "abort",
            JoinCondition = s.JoinCondition ?? "all_succeeded",
            IsSoftDisabled = s.IsSoftDisabled,
            Priority = s.Priority ?? 50,
            RequiredResourcesJson = s.RequiredResourcesJson ?? "{}",
            SuccessExitCodes = s.SuccessExitCodes,
            LogMatchPattern = s.LogMatchPattern,
            LogMatchIndicatesFailure = s.LogMatchIndicatesFailure,
            PreconditionExpression = s.PreconditionExpression,
            PositionX = s.PositionX,
            PositionY = s.PositionY
        };
        stepsByKey[step.StepKey] = step;
        workflow.Steps.Add(step);
    }

    foreach (var d in dependencies)
    {
        workflow.Dependencies.Add(new StepDependency
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflow.Id,
            StepId = stepsByKey[d.StepKey].Id,
            DependsOnStepId = stepsByKey[d.DependsOnStepKey].Id,
            Condition = d.Condition ?? "on_success"
        });
    }

    return workflow;
}

static JoinCondition ParseJoinCondition(string? value) => value?.ToLowerInvariant() switch
{
    "all_completed" or "allcompleted" => JoinCondition.AllCompleted,
    "any_succeeded" or "anysucceeded" => JoinCondition.AnySucceeded,
    _ => JoinCondition.AllSucceeded
};

static DependencyCondition ParseDependencyCondition(string? value) => value?.ToLowerInvariant() switch
{
    "on_completed" or "oncompleted" => DependencyCondition.OnCompleted,
    "on_failed" or "onfailed" => DependencyCondition.OnFailed,
    _ => DependencyCondition.OnSuccess
};

public sealed record LoginRequest(string Username, string Password, string? Provider = "Local");
public sealed record CreateUserRequest(string Username, string? DisplayName, string? Email, string? Password, string? AuthProvider = "Local", string? RoleName = "Viewer");
public sealed record CreateCalendarRequest(string Code, string Name, string? Description, string? TimeZoneId = "UTC");
public sealed record UpdateCalendarRequest(string Name, string? Description, string? TimeZoneId = "UTC", bool? IsActive = true);
public sealed record AddHolidayRequest(DateOnly HolidayDate, string Name);
public sealed record UpsertSecretRequest(string Key, string Value, string? Description);
public sealed record ImportPgpKeyRequest(string Name, string KeyType, string KeyMaterial, string? Fingerprint = null);
public sealed record CreateConnectionRequest(string Name, string ConnectionType, string ConfigJson);
public sealed record TestConnectionRequest(string ConnectionType, string ConfigJson);
public sealed record CreateRuleSetRequest(string Name, string? Description, string RulesJson);
public sealed record ValidateRulesRequest(string RulesJson);
public sealed record GuessFormatRequest(string SampleText, string? LocalLlmEndpoint = null, string? Model = null);
public sealed record FormulaPreviewRequest(string Expression, string? CalendarCode = null, DateOnly? ReferenceDate = null);
public sealed record CreateScheduleRequest(string Name, string TriggerType, string ConfigJson, string? OverlapPolicy = "skip", bool? IsEnabled = true, bool? RunLastMissed = false);
public sealed record TriggerRunRequest(string? TriggeredBy = "api", Dictionary<string, string>? Parameters = null, bool IgnoreHold = false);
public sealed record CreateAgentRequest(string Name, string? HostName, string? OsPlatform, string? Architecture, bool IsCoLocated, IReadOnlyList<string>? Queues, IReadOnlyList<string>? SupportedStepTypes);

public sealed record CreateWorkflowRequest(
    string Key,
    string Name,
    string? Description,
    string? VariablesJson,
    IReadOnlyList<CreateStepRequest> Steps,
    IReadOnlyList<CreateDependencyRequest> Dependencies,
    string? SlaDeadlineTime = null,
    string? SlaTimeZoneId = "UTC",
    int? SlaMaxDurationMinutes = null,
    int? SlaWarningPercent = 80,
    string? FolderPath = "/",
    string? TagsJson = "[]");

public sealed record UpdateWorkflowRequest(
    string Name,
    string? Description,
    string? VariablesJson,
    IReadOnlyList<CreateStepRequest> Steps,
    IReadOnlyList<CreateDependencyRequest> Dependencies,
    bool SaveAsNewVersion = false,
    string? SlaDeadlineTime = null,
    string? SlaTimeZoneId = null,
    int? SlaMaxDurationMinutes = null,
    int? SlaWarningPercent = null,
    string? FolderPath = null,
    string? TagsJson = null);

public sealed record CreateStepRequest(
    string StepKey,
    string? Name,
    string? StepType,
    string? TargetSelectorJson,
    string? InputsJson,
    string? OutputsJson,
    string? RetryPolicyJson,
    int? TimeoutSeconds,
    string? OnFailure,
    string? JoinCondition,
    double PositionX = 0,
    double PositionY = 0,
    bool IsSoftDisabled = false,
    int? Priority = 50,
    string? RequiredResourcesJson = null,
    string? SuccessExitCodes = null,
    string? LogMatchPattern = null,
    bool LogMatchIndicatesFailure = false,
    string? PreconditionExpression = null);

public sealed record CreateDependencyRequest(
    string StepKey,
    string DependsOnStepKey,
    string? Condition = "on_success");

public partial class Program { }
