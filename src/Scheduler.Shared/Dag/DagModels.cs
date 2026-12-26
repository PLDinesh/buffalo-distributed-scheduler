using Scheduler.Shared.Models;

namespace Scheduler.Shared.Dag;

public sealed record DagNode(string StepKey, JoinCondition JoinCondition = JoinCondition.AllSucceeded);

public sealed record DagEdge(
    string FromStepKey,
    string ToStepKey,
    DependencyCondition Condition = DependencyCondition.OnSuccess);

public sealed record DagDefinition(IReadOnlyList<DagNode> Nodes, IReadOnlyList<DagEdge> Edges);

public sealed record DagValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> TopologicalOrder);
