using Microsoft.EntityFrameworkCore;
using Scheduler.Manager.Data;

namespace Scheduler.Manager.Scheduling;

public sealed record OverlapDecision(bool ShouldStart, string Reason);

public static class OverlapPolicyEvaluator
{
    public static async Task<OverlapDecision> EvaluateAsync(
        SchedulerDbContext db,
        Guid workflowId,
        string overlapPolicy,
        CancellationToken ct = default)
    {
        var activeRuns = await db.WorkflowRuns
            .Where(r => r.WorkflowId == workflowId && (r.Status == "Running" || r.Status == "Queued"))
            .ToListAsync(ct);

        switch (overlapPolicy.ToLowerInvariant())
        {
            case "allow":
                return new OverlapDecision(true, "Overlap policy 'allow' permits concurrent runs.");

            case "skip":
                return activeRuns.Count > 0
                    ? new OverlapDecision(false, "Skipped because an active run is already in progress.")
                    : new OverlapDecision(true, "No active runs.");

            case "queue_one":
                return activeRuns.Any(r => r.Status == "Queued")
                    ? new OverlapDecision(false, "Skipped because a run is already queued.")
                    : new OverlapDecision(true, "Allowed to queue one run.");

            case "cancel_previous":
                if (activeRuns.Count > 0)
                {
                    var now = DateTime.UtcNow;
                    foreach (var run in activeRuns)
                    {
                        run.Status = "Cancelled";
                        run.CompletedAtUtc = now;
                        run.ErrorMessage = "Cancelled by overlap policy 'cancel_previous'.";
                    }

                    await db.SaveChangesAsync(ct);
                }

                return new OverlapDecision(true, activeRuns.Count > 0
                    ? $"Cancelled {activeRuns.Count} previous run(s)."
                    : "No active runs to cancel.");

            default:
                return new OverlapDecision(activeRuns.Count == 0, "Default overlap check.");
        }
    }
}
