using Scheduler.Shared.Dag;
using Scheduler.Shared.Models;
using Xunit;

namespace Scheduler.Shared.Tests;

public sealed class DagValidatorTests
{
    [Fact]
    public void Validate_LinearWorkflow_ReturnsDeterministicTopologicalOrder()
    {
        var dag = new DagDefinition(
            [new("step_c"), new("step_a"), new("step_b")],
            [new("step_a", "step_b"), new("step_b", "step_c")]);

        var result = DagValidator.Validate(dag);

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
        Assert.Equal(["step_a", "step_b", "step_c"], result.TopologicalOrder);
    }

    [Fact]
    public void Validate_ParallelDiamond_IsValid()
    {
        var dag = new DagDefinition(
            [new("A"), new("B"), new("C"), new("D", JoinCondition.AllSucceeded)],
            [new("A", "B"), new("A", "C"), new("B", "D"), new("C", "D")]);

        var result = DagValidator.Validate(dag);

        Assert.True(result.IsValid);
        Assert.Equal("A", result.TopologicalOrder[0]);
        Assert.Equal("D", result.TopologicalOrder[^1]);
        Assert.Equal(["A", "B", "C", "D"], result.TopologicalOrder);
    }

    [Fact]
    public void Validate_DirectCycle_IsRejected()
    {
        var dag = new DagDefinition(
            [new("A"), new("B")],
            [new("A", "B"), new("B", "A")]);

        var result = DagValidator.Validate(dag);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Cycle", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_ThreeNodeCycle_IsRejected()
    {
        var dag = new DagDefinition(
            [new("A"), new("B"), new("C")],
            [new("A", "B"), new("B", "C"), new("C", "A")]);

        var result = DagValidator.Validate(dag);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Cycle", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_SelfLoop_IsRejected()
    {
        var dag = new DagDefinition([new("A")], [new("A", "A")]);

        var result = DagValidator.Validate(dag);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Self-loop", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_MissingDependencyEndpoint_IsRejected()
    {
        var dag = new DagDefinition([new("A")], [new("MISSING", "A")]);

        var result = DagValidator.Validate(dag);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("MISSING", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_EmptyGraph_IsRejected()
    {
        var dag = new DagDefinition([], []);

        var result = DagValidator.Validate(dag);

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_DuplicateStepKey_IsRejected()
    {
        var dag = new DagDefinition([new("A"), new("A")], []);

        var result = DagValidator.Validate(dag);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Duplicate", StringComparison.OrdinalIgnoreCase));
    }
}
