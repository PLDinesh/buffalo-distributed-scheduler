namespace Scheduler.Shared.Dag;

public static class DagValidator
{
    public static DagValidationResult Validate(DagDefinition dag)
    {
        ArgumentNullException.ThrowIfNull(dag);

        var errors = new List<string>();
        var nodes = dag.Nodes ?? [];
        var edges = dag.Edges ?? [];

        if (nodes.Count == 0)
        {
            errors.Add("Workflow DAG must contain at least one step.");
            return new DagValidationResult(false, errors, []);
        }

        var nodeSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (string.IsNullOrWhiteSpace(node.StepKey))
            {
                errors.Add("Step key cannot be empty or whitespace.");
                continue;
            }

            if (!nodeSet.Add(node.StepKey))
            {
                errors.Add($"Duplicate step key '{node.StepKey}' detected.");
            }
        }

        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var inDegree = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var key in nodeSet)
        {
            adjacency[key] = [];
            inDegree[key] = 0;
        }

        foreach (var edge in edges)
        {
            if (!nodeSet.Contains(edge.FromStepKey))
            {
                errors.Add($"Edge source step '{edge.FromStepKey}' does not exist in workflow.");
                continue;
            }

            if (!nodeSet.Contains(edge.ToStepKey))
            {
                errors.Add($"Edge target step '{edge.ToStepKey}' does not exist in workflow.");
                continue;
            }

            if (string.Equals(edge.FromStepKey, edge.ToStepKey, StringComparison.Ordinal))
            {
                errors.Add($"Self-loop detected on step '{edge.FromStepKey}'.");
                continue;
            }

            adjacency[edge.FromStepKey].Add(edge.ToStepKey);
            inDegree[edge.ToStepKey]++;
        }

        if (errors.Count > 0)
        {
            return new DagValidationResult(false, errors, []);
        }

        // Kahn's algorithm with SortedSet for deterministic ordering
        var ready = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (key, degree) in inDegree)
        {
            if (degree == 0)
            {
                ready.Add(key);
            }
        }

        var order = new List<string>(nodeSet.Count);
        var remainingInDegree = new Dictionary<string, int>(inDegree, StringComparer.Ordinal);

        while (ready.Count > 0)
        {
            var current = ready.Min!;
            ready.Remove(current);
            order.Add(current);

            foreach (var next in adjacency[current])
            {
                remainingInDegree[next]--;
                if (remainingInDegree[next] == 0)
                {
                    ready.Add(next);
                }
            }
        }

        if (order.Count != nodeSet.Count)
        {
            var cycleNodes = nodeSet
                .Where(k => remainingInDegree[k] > 0)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();

            errors.Add($"Cycle detected in workflow DAG involving steps: {string.Join(", ", cycleNodes)}.");
            return new DagValidationResult(false, errors, []);
        }

        // Reachability check from root nodes (nodes with 0 incoming edges)
        var roots = inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(roots);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current))
            {
                continue;
            }

            foreach (var next in adjacency[current])
            {
                if (!visited.Contains(next))
                {
                    queue.Enqueue(next);
                }
            }
        }

        if (visited.Count != nodeSet.Count)
        {
            var unreachable = nodeSet
                .Where(k => !visited.Contains(k))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            errors.Add($"Unreachable steps detected: {string.Join(", ", unreachable)}.");
            return new DagValidationResult(false, errors, []);
        }

        return new DagValidationResult(true, [], order);
    }
}
