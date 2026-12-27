using Scheduler.Shared.Execution;
using Scheduler.Shared.Variables;
using Xunit;

namespace Scheduler.Shared.Tests;

public sealed class MilestoneBSharedTests
{
    [Theory]
    [InlineData(null, 0, true)]
    [InlineData(null, 1, false)]
    [InlineData("", 0, true)]
    [InlineData("0,2,5-7", 0, true)]
    [InlineData("0,2,5-7", 2, true)]
    [InlineData("0,2,5-7", 6, true)]
    [InlineData("0,2,5-7", 4, false)]
    [InlineData("-2--1,0", -1, true)]
    public void ExitCodeRuleEvaluator_EvaluatesRulesCorrectly(string? rule, int exitCode, bool expected)
    {
        Assert.Equal(expected, ExitCodeRuleEvaluator.IsSuccess(rule, exitCode));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("env == prod", true)]
    [InlineData("env != prod", false)]
    [InlineData("count > 5", true)]
    [InlineData("count <= 5", false)]
    [InlineData("region contains east", true)]
    [InlineData("enabled", true)]
    [InlineData("disabled", false)]
    public void ConditionEvaluator_EvaluatesExpressions(string? expr, bool expected)
    {
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["env"] = "prod",
            ["count"] = "10",
            ["region"] = "us-east-1",
            ["enabled"] = "true",
            ["disabled"] = "false"
        };
        Assert.Equal(expected, ConditionEvaluator.Evaluate(expr, vars));
    }
}
