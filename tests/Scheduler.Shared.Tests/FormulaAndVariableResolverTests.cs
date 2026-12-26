using Scheduler.Shared.Calendars;
using Scheduler.Shared.Models;
using Scheduler.Shared.Variables;
using Xunit;

namespace Scheduler.Shared.Tests;

public sealed class FormulaAndVariableResolverTests
{
    private static FormulaEvaluator CreateEvaluator()
    {
        var usGeneral = new BusinessCalendar("US_GENERAL", "US General");
        var usBank = new BusinessCalendar("US_BANK", "US Bank", [new DateOnly(2026, 10, 12)]);
        return new FormulaEvaluator(new CalendarRegistry([usGeneral, usBank], "US_GENERAL"));
    }

    [Fact]
    public void Evaluate_AllCalendarFunctions_Work()
    {
        var eval = CreateEvaluator();
        var refDate = new DateOnly(2026, 5, 15);

        Assert.Equal(new DateOnly(2026, 5, 15), eval.Evaluate("today", refDate).AsDate());
        Assert.Equal(new DateOnly(2026, 5, 14), eval.Evaluate("yesterday", refDate).AsDate());
        Assert.Equal(new DateOnly(2026, 5, 12), eval.Evaluate("t-3", refDate).AsDate());
        Assert.Equal(new DateOnly(2026, 5, 20), eval.Evaluate("t+5", refDate).AsDate());
        Assert.Equal(new DateOnly(2026, 4, 1), eval.Evaluate("prev_month_start", refDate).AsDate());
        Assert.Equal(new DateOnly(2026, 4, 30), eval.Evaluate("prev_month_end", refDate).AsDate());
        Assert.Equal(new DateOnly(2026, 1, 1), eval.Evaluate("prev_quarter_start", refDate).AsDate());
        Assert.Equal(new DateOnly(2026, 3, 31), eval.Evaluate("prev_quarter_end", refDate).AsDate());
        Assert.Equal(new DateOnly(2025, 1, 1), eval.Evaluate("prev_year_start", refDate).AsDate());
        Assert.Equal(new DateOnly(2025, 12, 31), eval.Evaluate("prev_year_end", refDate).AsDate());
    }

    [Fact]
    public void Evaluate_BusinessFunctionsWithNamedCalendar_Work()
    {
        var eval = CreateEvaluator();
        var tuesdayAfterColumbus = new DateOnly(2026, 10, 13);

        Assert.Equal(new DateOnly(2026, 10, 12), eval.Evaluate("biz_prev", tuesdayAfterColumbus).AsDate());
        Assert.Equal(new DateOnly(2026, 10, 9), eval.Evaluate("biz_prev('US_BANK')", tuesdayAfterColumbus).AsDate());
        Assert.Equal(new DateOnly(2026, 10, 9), eval.Evaluate("biz_t-1('US_BANK')", tuesdayAfterColumbus).AsDate());
        Assert.Equal(new DateOnly(2026, 10, 14), eval.Evaluate("biz_t+1('US_BANK')", tuesdayAfterColumbus).AsDate());
        Assert.Equal(new DateOnly(2026, 10, 9), eval.Evaluate("biz_today('US_BANK')", new DateOnly(2026, 10, 12)).AsDate());
    }

    [Fact]
    public void Evaluate_ArithmeticAndStringFormatting_Work()
    {
        var eval = CreateEvaluator();
        var refDate = new DateOnly(2026, 5, 15);

        Assert.Equal(14, eval.Evaluate("(2 + 5) * 2", refDate).AsInt());
        Assert.Equal(3, eval.Evaluate("10 - 14 / 2", refDate).AsInt());
        Assert.Equal(1, eval.Evaluate("10 % 3", refDate).AsInt());
        Assert.Equal("report_20260515.csv", eval.Evaluate("concat('report_', format(today, 'yyyyMMdd'), '.csv')", refDate).AsString());
        Assert.Equal("HELLO_WORLD", eval.Evaluate("upper('hello') + '_' + upper('world')", refDate).AsString());
    }

    [Fact]
    public void Resolve_FollowsStrictPrecedenceOrder()
    {
        var resolver = new VariableResolver(CreateEvaluator());
        var refDate = new DateOnly(2026, 5, 15);

        var defs = new List<VariableDefinition>
        {
            new("env", VariableType.String, DefaultValue: "dev"),
            new("batch_size", VariableType.Integer, DefaultValue: "10"),
            new("region", VariableType.String, DefaultValue: "us-east"),
            new("run_date", VariableType.Date, DefaultValue: "2020-01-01", Formula: "today")
        };

        var triggerPayload = new Dictionary<string, string>
        {
            ["env"] = "staging",
            ["batch_size"] = "50",
            ["run_date"] = "2021-01-01"
        };

        var manualParams = new Dictionary<string, string>
        {
            ["batch_size"] = "100",
            ["run_date"] = "2022-01-01"
        };

        var resolved = resolver.Resolve(defs, refDate, triggerPayload, manualParams);

        Assert.Equal("staging", resolved["env"].AsString());       // trigger overrides default
        Assert.Equal("us-east", resolved["region"].AsString());    // default kept
        Assert.Equal(100, resolved["batch_size"].AsInt());         // manual overrides trigger & default
        Assert.Equal(refDate, resolved["run_date"].AsDate());      // formula overrides everything
    }

    [Fact]
    public void Resolve_CircularFormula_ThrowsFormulaEvaluationException()
    {
        var resolver = new VariableResolver(CreateEvaluator());
        var defs = new List<VariableDefinition>
        {
            new("a", VariableType.Integer, Formula: "b + 1"),
            new("b", VariableType.Integer, Formula: "a + 1")
        };

        Assert.Throws<FormulaEvaluationException>(() => resolver.Resolve(defs, new DateOnly(2026, 5, 15)));
    }

    [Fact]
    public void ApplyStepOutputs_UpdatesRuntimeVariables()
    {
        var vars = new Dictionary<string, VariableValue>
        {
            ["row_count"] = new(VariableType.Integer, 0L)
        };

        VariableResolver.ApplyStepOutputs(
            vars,
            new Dictionary<string, string> { ["row_count"] = "42", ["output_file"] = "data.parquet" });

        Assert.Equal(42, vars["row_count"].AsInt());
        Assert.Equal("data.parquet", vars["output_file"].AsString());
    }
}
