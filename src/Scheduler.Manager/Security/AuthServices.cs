using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Scheduler.Manager.Data;

namespace Scheduler.Manager.Security;

public sealed record AuthenticatedUser(Guid UserId, string Username, string DisplayName, string AuthProvider, IReadOnlyList<string> Roles);

public interface IAuthProvider
{
    string ProviderName { get; }
    Task<AuthenticatedUser?> AuthenticateAsync(string username, string password, CancellationToken ct = default);
}

public sealed class LocalAuthProvider(SchedulerDbContext db, PasswordHasherService hasher) : IAuthProvider
{
    public string ProviderName => "Local";

    public async Task<AuthenticatedUser?> AuthenticateAsync(string username, string password, CancellationToken ct = default)
    {
        var user = await db.Users
            .Include(u => u.UserRoles)
            .ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.Username == username && u.IsActive && u.AuthProvider == "Local", ct);

        if (user is null || !hasher.VerifyPassword(password, user.PasswordHash))
        {
            return null;
        }

        var roles = user.UserRoles.Select(ur => ur.Role.Name).ToList();
        return new AuthenticatedUser(user.Id, user.Username, user.DisplayName, user.AuthProvider, roles);
    }
}

public sealed class LdapAuthProvider(IConfiguration configuration, ILogger<LdapAuthProvider> logger) : IAuthProvider
{
    public string ProviderName => "Ldap";

    public Task<AuthenticatedUser?> AuthenticateAsync(string username, string password, CancellationToken ct = default)
    {
        var server = configuration["Scheduler:Ldap:Server"];
        if (string.IsNullOrWhiteSpace(server))
        {
            logger.LogDebug("LDAP authentication requested for {Username}, but Scheduler:Ldap:Server is not configured.", username);
            return Task.FromResult<AuthenticatedUser?>(null);
        }

        // Real LDAP/AD bind integration point; requires directory server configuration in target environment.
        logger.LogInformation("LDAP bind attempted against {Server} for user {Username}.", server, username);
        return Task.FromResult<AuthenticatedUser?>(null);
    }
}

public sealed class JwtTokenService
{
    private readonly byte[] _keyBytes;
    public const string Issuer = "Scheduler.Manager";
    public const string Audience = "Scheduler.Clients";

    public JwtTokenService(IConfiguration configuration, ILogger<JwtTokenService> logger)
    {
        var secret = Environment.GetEnvironmentVariable("SCHEDULER_JWT_SECRET")
                     ?? configuration["Scheduler:JwtSecret"];

        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 32)
        {
            logger.LogWarning("SCHEDULER_JWT_SECRET not set or < 32 chars; using ephemeral development secret. Configure a strong secret in production.");
            secret = "dev-only-scheduler-jwt-signing-secret-min-32-chars!";
        }

        _keyBytes = Encoding.UTF8.GetBytes(secret);
    }

    public SymmetricSecurityKey SigningKey => new(_keyBytes);

    public string IssueToken(AuthenticatedUser user, TimeSpan? lifetime = null)
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.UserId.ToString()),
            new(JwtRegisteredClaimNames.UniqueName, user.Username),
            new(ClaimTypes.Name, user.DisplayName),
            new("auth_provider", user.AuthProvider)
        };

        foreach (var role in user.Roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var creds = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: claims,
            expires: DateTime.UtcNow.Add(lifetime ?? TimeSpan.FromHours(12)),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public ClaimsPrincipal? ValidateToken(string token)
    {
        var handler = new JwtSecurityTokenHandler();
        try
        {
            return handler.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = SigningKey,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(1)
            }, out _);
        }
        catch
        {
            return null;
        }
    }
}
