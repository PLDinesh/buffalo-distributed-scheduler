using Scheduler.Shared.Models;

namespace Scheduler.Shared.Dag;

public static class DagExecutionPlanner
{
    public static IReadOnlyList<string> GetReadySteps(
        DagDefinition dag,
        IReadOnlyDictionary<string, StepRunStatus> currentStates)
    {
        ArgumentNullException.ThrowIfNull(dag);
        ArgumentNullException.ThrowIfNull(currentStates);

        var incomingByTarget = BuildIncomingMap(dag);
        var ready = new List<string>();

        foreach (var node in dag.Nodes.OrderBy(n => n.StepKey, StringComparer.Ordinal))
        {
            var status = currentStates.GetValueOrDefault(node.StepKey, StepRunStatus.Pending);
            if (status != StepRunStatus.Pending)
            {
                continue;
            }

            var incoming = incomingByTarget[node.StepKey];
            if (incoming.Count == 0)
            {
                ready.Add(node.StepKey);
                continue;
            }

            if (IsReadyForJoin(node.JoinCondition, incoming, currentStates))
            {
                ready.Add(node.StepKey);
            }
        }

        return ready;
    }

    public static IReadOnlyList<string> GetSkippableSteps(
        DagDefinition dag,
        IReadOnlyDictionary<string, StepRunStatus> currentStates)
    {
        ArgumentNullException.ThrowIfNull(dag);
        ArgumentNullException.ThrowIfNull(currentStates);

        var incomingByTarget = BuildIncomingMap(dag);
        var skippable = new List<string>();

        foreach (var node in dag.Nodes.OrderBy(n => n.StepKey, StringComparer.Ordinal))
        {
            var status = currentStates.GetValueOrDefault(node.StepKey, StepRunStatus.Pending);
            if (status != StepRunStatus.Pending)
            {
                continue;
            }

            var incoming = incomingByTarget[node.StepKey];
            if (incoming.Count == 0)
            {
                continue;
            }

            if (ShouldSkipForJoin(node.JoinCondition, incoming, currentStates))
            {
                skippable.Add(node.StepKey);
            }
        }

        return skippable;
    }

    private static Dictionary<string, List<DagEdge>> BuildIncomingMap(DagDefinition dag)
    {
        var map = dag.Nodes.ToDictionary(n => n.StepKey, _ => new List<DagEdge>(), StringComparer.Ordinal);
        foreach (var edge in dag.Edges)
        {
            if (map.TryGetValue(edge.ToStepKey, out var list))
            {
                list.Add(edge);
            }
        }

        return map;
    }

    private static bool IsReadyForJoin(
        JoinCondition joinCondition,
        IReadOnlyList<DagEdge> incoming,
        IReadOnlyDictionary<string, StepRunStatus> currentStates)
    {
        return joinCondition switch
        {
            JoinCondition.AllSucceeded or JoinCondition.AllCompleted =>
                incoming.All(e => IsEdgeSatisfied(e, currentStates.GetValueOrDefault(e.FromStepKey, StepRunStatus.Pending), joinCondition)),
            JoinCondition.AnySucceeded =>
                incoming.Any(e => IsEdgeSatisfied(e, currentStates.GetValueOrDefault(e.FromStepKey, StepRunStatus.Pending), JoinCondition.AnySucceeded)),
            _ => false
        };
    }

    private static bool ShouldSkipForJoin(
        JoinCondition joinCondition,
        IReadOnlyList<DagEdge> incoming,
        IReadOnlyDictionary<string, StepRunStatus> currentStates)
    {
        var allTerminal = incoming.All(e =>
            currentStates.GetValueOrDefault(e.FromStepKey, StepRunStatus.Pending).IsTerminal());

        if (joinCondition == JoinCondition.AnySucceeded)
        {
            if (!allTerminal)
            {
                return false;
            }

            return !incoming.Any(e =>
                IsEdgeSatisfied(e, currentStates.GetValueOrDefault(e.FromStepKey, StepRunStatus.Pending), JoinCondition.AnySucceeded));
        }

        // For AllSucceeded / AllCompleted: if any edge is terminally unsatisfied, the join can never trigger
        return incoming.Any(e =>
        {
            var depStatus = currentStates.GetValueOrDefault(e.FromStepKey, StepRunStatus.Pending);
            return depStatus.IsTerminal() && !IsEdgeSatisfied(e, depStatus, joinCondition);
        });
    }

    private static bool IsEdgeSatisfied(DagEdge edge, StepRunStatus predecessorStatus, JoinCondition joinCondition)
    {
        if (!predecessorStatus.IsTerminal())
        {
            return false;
        }

        if (joinCondition == JoinCondition.AllCompleted)
        {
            return true;
        }

        return edge.Condition switch
        {
            DependencyCondition.OnSuccess => predecessorStatus == StepRunStatus.Succeeded,
            DependencyCondition.OnCompleted => predecessorStatus.IsTerminal(),
            DependencyCondition.OnFailed => predecessorStatus == StepRunStatus.Failed,
            _ => false
        };
    }
}
