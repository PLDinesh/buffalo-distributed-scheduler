using System.Globalization;
using Scheduler.Shared.Models;

namespace Scheduler.Shared.Variables;

public sealed record VariableDefinition(
    string Name,
    VariableType Type,
    string? DefaultValue = null,
    string? Formula = null,
    bool Required = false,
    IReadOnlyList<string>? AllowedValues = null,
    string? Description = null);

public sealed class FormulaEvaluationException : Exception
{
    public FormulaEvaluationException(string message) : base(message) { }
    public FormulaEvaluationException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed record VariableValue(VariableType Type, object Value)
{
    public DateOnly AsDate() => Value switch
    {
        DateOnly d => d,
        DateTime dt => DateOnly.FromDateTime(dt),
        string s when DateOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) => d,
        _ => throw new FormulaEvaluationException($"Cannot convert value '{Value}' ({Type}) to Date.")
    };

    public DateTime AsDateTime() => Value switch
    {
        DateTime dt => dt,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt) => dt,
        _ => throw new FormulaEvaluationException($"Cannot convert value '{Value}' ({Type}) to DateTime.")
    };

    public long AsInt() => Value switch
    {
        long l => l,
        int i => i,
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => l,
        _ => throw new FormulaEvaluationException($"Cannot convert value '{Value}' ({Type}) to Integer.")
    };

    public string AsString() => Value switch
    {
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        string s => s,
        _ => Value.ToString() ?? string.Empty
    };

    public string Format(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return AsString();
        }

        return Value switch
        {
            DateOnly d => d.ToString(format, CultureInfo.InvariantCulture),
            DateTime dt => dt.ToString(format, CultureInfo.InvariantCulture),
            long l => l.ToString(format, CultureInfo.InvariantCulture),
            int i => i.ToString(format, CultureInfo.InvariantCulture),
            _ => AsString()
        };
    }

    public static VariableValue Parse(VariableType type, string raw)
    {
        return type switch
        {
            VariableType.Date => DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? new VariableValue(VariableType.Date, d)
                : throw new FormulaEvaluationException($"Invalid date value '{raw}'."),
            VariableType.DateTime => DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
                ? new VariableValue(VariableType.DateTime, dt)
                : throw new FormulaEvaluationException($"Invalid datetime value '{raw}'."),
            VariableType.Integer => long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)
                ? new VariableValue(VariableType.Integer, l)
                : throw new FormulaEvaluationException($"Invalid integer value '{raw}'."),
            VariableType.String => new VariableValue(VariableType.String, raw),
            _ => throw new FormulaEvaluationException($"Unsupported variable type '{type}'.")
        };
    }

    public VariableValue CoerceTo(VariableType targetType)
    {
        if (Type == targetType)
        {
            return this;
        }

        return targetType switch
        {
            VariableType.Date => new VariableValue(VariableType.Date, AsDate()),
            VariableType.DateTime => new VariableValue(VariableType.DateTime, AsDateTime()),
            VariableType.Integer => new VariableValue(VariableType.Integer, AsInt()),
            VariableType.String => new VariableValue(VariableType.String, AsString()),
            _ => throw new FormulaEvaluationException($"Unsupported target variable type '{targetType}'.")
        };
    }
}
