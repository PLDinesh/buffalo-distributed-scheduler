using System.Dynamic;
using System.Text.Json;
using RulesEngine.Models;
using Scheduler.Executors.Core;

namespace Scheduler.Executors.Rules;

public sealed class RulesStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["rules"];

    public static (bool IsValid, string? Error) ValidateRulesJson(string workflowsJson)
    {
        try
        {
            var workflows = JsonSerializer.Deserialize<Workflow[]>(workflowsJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (workflows is null || workflows.Length == 0)
            {
                return (false, "At least one rule workflow definition is required.");
            }

            _ = new RulesEngine.RulesEngine(workflows);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var root = doc.RootElement;
        var rulesJson = root.GetProperty("rulesJson").GetString() ?? "[]";
        var workflowName = root.GetProperty("workflowName").GetString() ?? string.Empty;
        var rowsJson = root.TryGetProperty("rowsJson", out var rj) ? rj.GetString() ?? "[]" : "[]";

        var workflows = JsonSerializer.Deserialize<Workflow[]>(rulesJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                        ?? throw new InvalidOperationException("Invalid rulesJson.");
        var engine = new RulesEngine.RulesEngine(workflows);

        var rows = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(rowsJson) ?? [];
        var matched = new List<Dictionary<string, object?>>();

        foreach (var row in rows)
        {
            var dictObj = ConvertToPrimitiveDict(row);
            var expando = new ExpandoObject();
            var expandoDict = (IDictionary<string, object?>)expando;
            foreach (var (k, v) in dictObj)
            {
                expandoDict[k] = v;
            }

            var results = await engine.ExecuteAllRulesAsync(workflowName, expando);
            if (results.All(r => r.IsSuccess))
            {
                matched.Add(dictObj);
            }
        }

        return StepExecutionResult.Ok(
            $"RulesEngine '{workflowName}' evaluated {rows.Count} row(s); {matched.Count} matched.",
            new Dictionary<string, string>
            {
                ["input_count"] = rows.Count.ToString(),
                ["matched_count"] = matched.Count.ToString(),
                ["matched_json"] = JsonSerializer.Serialize(matched)
            });
    }

    private static Dictionary<string, object?> ConvertToPrimitiveDict(Dictionary<string, JsonElement> source)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, elem) in source)
        {
            dict[key] = elem.ValueKind switch
            {
                JsonValueKind.String => elem.GetString(),
                JsonValueKind.Number when elem.TryGetInt64(out var l) => l,
                JsonValueKind.Number => elem.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => elem.GetRawText()
            };
        }

        return dict;
    }
}
