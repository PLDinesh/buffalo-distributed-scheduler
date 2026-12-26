using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using Scheduler.Executors.Core;

namespace Scheduler.Executors.Database;

public static partial class SqlParameterDetector
{
    public static IReadOnlyList<string> DetectParameters(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        // Strip single-quoted string literals to avoid false positives
        var sanitized = SingleQuotedLiteralRegex().Replace(sql, "''");
        var matches = ParameterTokenRegex().Matches(sanitized);

        return matches
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [GeneratedRegex(@"'(?:''|[^'])*'")]
    private static partial Regex SingleQuotedLiteralRegex();

    [GeneratedRegex(@"(?<![@:])[@:]([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex ParameterTokenRegex();
}

public static class DbConnectionFactory
{
    public static readonly HashSet<string> SupportedProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "sqlserver",
        "mysql",
        "postgresql",
        "oracle"
    };

    public static DbConnection Create(string provider, string connectionString)
    {
        return provider.ToLowerInvariant() switch
        {
            "sqlserver" => new SqlConnection(connectionString),
            "mysql" => new MySqlConnection(connectionString),
            "postgresql" => new NpgsqlConnection(connectionString),
            "oracle" => new OracleConnection(connectionString),
            _ => throw new NotSupportedException(
                $"Unsupported database provider '{provider}'. Supported providers: SqlServer, MySql, PostgreSql, Oracle.")
        };
    }
}

public sealed class DatabaseStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["database"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var root = doc.RootElement;

        var provider = root.TryGetProperty("provider", out var p) ? p.GetString() ?? string.Empty : string.Empty;
        var connectionString = root.TryGetProperty("connectionString", out var cs) ? cs.GetString() ?? string.Empty : string.Empty;
        var operation = root.TryGetProperty("operation", out var op) ? op.GetString() ?? "execute_sql" : "execute_sql";
        var sql = root.TryGetProperty("sql", out var s) ? s.GetString() ?? string.Empty : string.Empty;
        var maxRows = root.TryGetProperty("maxRows", out var mr) && mr.TryGetInt32(out var n) ? n : 1000;

        if (!DbConnectionFactory.SupportedProviders.Contains(provider))
        {
            return StepExecutionResult.Fail($"Unsupported database provider '{provider}'. Strictly allowed: SqlServer, MySql, PostgreSql, Oracle.");
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return StepExecutionResult.Fail("Database connectionString is required.");
        }

        await using var conn = DbConnectionFactory.Create(provider, connectionString);
        await conn.OpenAsync(ct);

        if (string.Equals(operation, "test_connection", StringComparison.OrdinalIgnoreCase))
        {
            return StepExecutionResult.Ok($"Successfully connected to {provider} ({conn.ServerVersion}).");
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = Math.Max(1, context.TimeoutSeconds);
        cmd.CommandType = operation is "execute_stored_proc" or "extract_stored_proc"
            ? CommandType.StoredProcedure
            : CommandType.Text;

        var explicitParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("parameters", out var paramsProp) && paramsProp.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in paramsProp.EnumerateObject())
            {
                explicitParams[prop.Name] = prop.Value.ToString();
            }
        }

        var detected = cmd.CommandType == CommandType.Text ? SqlParameterDetector.DetectParameters(sql) : explicitParams.Keys.ToList();
        var boundNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var paramName in detected.Concat(explicitParams.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string? value = null;
            if (explicitParams.TryGetValue(paramName, out var expVal))
            {
                value = expVal;
            }
            else if (context.Variables.TryGetValue(paramName, out var varVal))
            {
                value = varVal;
            }

            if (value is null || !boundNames.Add(paramName))
            {
                continue;
            }

            var parameter = cmd.CreateParameter();
            parameter.ParameterName = string.Equals(provider, "oracle", StringComparison.OrdinalIgnoreCase)
                ? paramName
                : $"@{paramName}";
            parameter.Value = value;
            cmd.Parameters.Add(parameter);
        }

        if (operation is "extract_sql" or "extract_stored_proc")
        {
            var rows = new List<Dictionary<string, object?>>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (rows.Count < maxRows && await reader.ReadAsync(ct))
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                rows.Add(row);
            }

            var json = JsonSerializer.Serialize(rows);
            return StepExecutionResult.Ok(
                $"Extracted {rows.Count} row(s) from {provider}.",
                new Dictionary<string, string> { ["row_count"] = rows.Count.ToString(), ["extracted_json"] = json });
        }

        var affected = await cmd.ExecuteNonQueryAsync(ct);
        return StepExecutionResult.Ok(
            $"Executed {operation} on {provider}. Rows affected: {affected}.",
            new Dictionary<string, string> { ["rows_affected"] = affected.ToString() });
    }
}
