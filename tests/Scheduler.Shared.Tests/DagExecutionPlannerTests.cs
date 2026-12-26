using Scheduler.Shared.Dag;
using Scheduler.Shared.Models;
using Xunit;

namespace Scheduler.Shared.Tests;

public sealed class DagExecutionPlannerTests
{
    private static DagDefinition BuildDiamond(JoinCondition joinCondition = JoinCondition.AllSucceeded) =>
        new(
            [new("A"), new("B"), new("C"), new("D", joinCondition)],
            [new("A", "B"), new("A", "C"), new("B", "D"), new("C", "D")]);

    [Fact]
    public void Diamond_AllSucceeded_DStartsOnlyAfterBothBAndCSucceed()
    {
        var dag = BuildDiamond(JoinCondition.AllSucceeded);
        var states = new Dictionary<string, StepRunStatus>
        {
            ["A"] = StepRunStatus.Pending,
            ["B"] = StepRunStatus.Pending,
            ["C"] = StepRunStatus.Pending,
            ["D"] = StepRunStatus.Pending
        };

        Assert.Equal(["A"], DagExecutionPlanner.GetReadySteps(dag, states));

        states["A"] = StepRunStatus.Succeeded;
        Assert.Equal(["B", "C"], DagExecutionPlanner.GetReadySteps(dag, states));

        states["B"] = StepRunStatus.Succeeded;
        states["C"] = StepRunStatus.Running;
        Assert.Empty(DagExecutionPlanner.GetReadySteps(dag, states));

        states["C"] = StepRunStatus.Succeeded;
        Assert.Equal(["D"], DagExecutionPlanner.GetReadySteps(dag, states));
    }

    [Fact]
    public void Diamond_AllSucceeded_SkipsDWhenBFails()
    {
        var dag = BuildDiamond(JoinCondition.AllSucceeded);
        var states = new Dictionary<string, StepRunStatus>
        {
            ["A"] = StepRunStatus.Succeeded,
            ["B"] = StepRunStatus.Failed,
            ["C"] = StepRunStatus.Succeeded,
            ["D"] = StepRunStatus.Pending
        };

        Assert.Empty(DagExecutionPlanner.GetReadySteps(dag, states));
        Assert.Equal(["D"], DagExecutionPlanner.GetSkippableSteps(dag, states));
    }

    [Fact]
    public void Diamond_AllCompleted_RunsDEvenWhenBFails()
    {
        var dag = BuildDiamond(JoinCondition.AllCompleted);
        var states = new Dictionary<string, StepRunStatus>
        {
            ["A"] = StepRunStatus.Succeeded,
            ["B"] = StepRunStatus.Failed,
            ["C"] = StepRunStatus.Succeeded,
            ["D"] = StepRunStatus.Pending
        };

        Assert.Equal(["D"], DagExecutionPlanner.GetReadySteps(dag, states));
    }

    [Fact]
    public void Diamond_AnySucceeded_RunsDAsSoonAsOneBranchSucceeds()
    {
        var dag = BuildDiamond(JoinCondition.AnySucceeded);
        var states = new Dictionary<string, StepRunStatus>
        {
            ["A"] = StepRunStatus.Succeeded,
            ["B"] = StepRunStatus.Succeeded,
            ["C"] = StepRunStatus.Running,
            ["D"] = StepRunStatus.Pending
        };

        Assert.Equal(["D"], DagExecutionPlanner.GetReadySteps(dag, states));
    }

    [Fact]
    public void Sequential_OnFailedBranch_TriggersOnlyOnFailure()
    {
        var dag = new DagDefinition(
            [new("A"), new("B"), new("ALERT")],
            [
                new("A", "B", DependencyCondition.OnSuccess),
                new("A", "ALERT", DependencyCondition.OnFailed)
            ]);

        var states = new Dictionary<string, StepRunStatus>
        {
            ["A"] = StepRunStatus.Failed,
            ["B"] = StepRunStatus.Pending,
            ["ALERT"] = StepRunStatus.Pending
        };

        Assert.Equal(["ALERT"], DagExecutionPlanner.GetReadySteps(dag, states));
        Assert.Equal(["B"], DagExecutionPlanner.GetSkippableSteps(dag, states));
    }
}
