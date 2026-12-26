using Scheduler.Shared.Models;

namespace Scheduler.Shared.Variables;

public sealed class VariableResolver
{
    private readonly FormulaEvaluator _evaluator;

    public VariableResolver(FormulaEvaluator evaluator)
    {
        _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
    }

    /// <summary>
    /// Resolves variables using strict precedence:
    /// Defaults &lt; Schedule/Trigger Payload &lt; Manual Run Params &lt; Formula Expressions.
    /// </summary>
    public Dictionary<string, VariableValue> Resolve(
        IReadOnlyList<VariableDefinition> definitions,
        DateOnly referenceDate,
        IReadOnlyDictionary<string, string>? triggerPayload = null,
        IReadOnlyDictionary<string, string>? manualRunParams = null)
    {
        var defMap = definitions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        var resolved = new Dictionary<string, VariableValue>(StringComparer.Ordinal);

        // 1. Defaults
        foreach (var def in definitions)
        {
            if (def.DefaultValue is not null)
            {
                resolved[def.Name] = VariableValue.Parse(def.Type, def.DefaultValue);
            }
        }

        // 2. Schedule / Trigger Payload overrides Defaults
        if (triggerPayload is not null)
        {
            foreach (var (key, rawValue) in triggerPayload)
            {
                var type = defMap.TryGetValue(key, out var def) ? def.Type : VariableType.String;
                resolved[key] = VariableValue.Parse(type, rawValue);
            }
        }

        // 3. Manual Run Params override Trigger Payload & Defaults
        if (manualRunParams is not null)
        {
            foreach (var (key, rawValue) in manualRunParams)
            {
                var type = defMap.TryGetValue(key, out var def) ? def.Type : VariableType.String;
                resolved[key] = VariableValue.Parse(type, rawValue);
            }
        }

        // 4. Formula Expressions have highest precedence (multi-pass for cross-variable references + cycle detection)
        var formulaDefs = definitions
            .Where(d => !string.IsNullOrWhiteSpace(d.Formula))
            .ToList();

        var remaining = new Dictionary<string, VariableDefinition>(
            formulaDefs.ToDictionary(d => d.Name, StringComparer.Ordinal),
            StringComparer.Ordinal);

        var maxPasses = remaining.Count + 1;
        for (var pass = 0; pass < maxPasses && remaining.Count > 0; pass++)
        {
            var resolvedThisPass = new List<string>();
            FormulaEvaluationException? lastError = null;

            foreach (var (name, def) in remaining)
            {
                // Skip if formula references another unresolved formula variable
                if (ReferencesAny(def.Formula!, remaining.Keys, name))
                {
                    continue;
                }

                try
                {
                    var rawResult = _evaluator.Evaluate(def.Formula!, referenceDate, resolved);
                    resolved[name] = rawResult.CoerceTo(def.Type);
                    resolvedThisPass.Add(name);
                }
                catch (FormulaEvaluationException ex)
                {
                    lastError = ex;
                }
            }

            foreach (var key in resolvedThisPass)
            {
                remaining.Remove(key);
            }

            if (resolvedThisPass.Count == 0 && remaining.Count > 0)
            {
                if (lastError is not null)
                {
                    throw lastError;
                }

                var cycleNames = string.Join(", ", remaining.Keys.OrderBy(k => k, StringComparer.Ordinal));
                throw new FormulaEvaluationException($"Circular or unresolvable formula dependency detected among variables: {cycleNames}.");
            }
        }

        return resolved;
    }

    public static void ApplyStepOutputs(
        IDictionary<string, VariableValue> current,
        IReadOnlyDictionary<string, string> stepOutputs,
        IReadOnlyDictionary<string, VariableType>? declaredTypes = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(stepOutputs);

        foreach (var (key, rawValue) in stepOutputs)
        {
            var type = declaredTypes is not null && declaredTypes.TryGetValue(key, out var declared)
                ? declared
                : current.TryGetValue(key, out var existing)
                    ? existing.Type
                    : VariableType.String;

            current[key] = VariableValue.Parse(type, rawValue);
        }
    }

    private static bool ReferencesAny(string formula, IEnumerable<string> candidates, string selfName)
    {
        foreach (var candidate in candidates)
        {
            if (string.Equals(candidate, selfName, StringComparison.Ordinal))
            {
                continue;
            }

            if (System.Text.RegularExpressions.Regex.IsMatch(
                    formula,
                    $@"\b{System.Text.RegularExpressions.Regex.Escape(candidate)}\b"))
            {
                return true;
            }
        }

        return false;
    }
}
