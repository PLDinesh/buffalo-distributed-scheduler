using System.Text.Json;

namespace Scheduler.Executors.Core;

public sealed class WaitStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["wait"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        var delay = TimeSpan.Zero;
        string description = "Wait completed immediately.";

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("seconds", out var secEl) && secEl.TryGetInt32(out var seconds) && seconds > 0)
            {
                delay = TimeSpan.FromSeconds(seconds);
                description = $"Waited {seconds} second(s).";
            }
            else if (root.TryGetProperty("untilUtc", out var untilEl) && TimeOnly.TryParse(untilEl.GetString(), out var targetTime))
            {
                var nowUtc = DateTime.UtcNow;
                var candidate = nowUtc.Date.Add(targetTime.ToTimeSpan());
                if (candidate <= nowUtc)
                {
                    candidate = candidate.AddDays(1);
                }

                delay = candidate - nowUtc;
                description = $"Waited until {candidate:O}.";
            }
        }
        catch (Exception ex)
        {
            return StepExecutionResult.Fail($"Invalid wait step configuration: {ex.Message}");
        }

        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, ct);
        }

        return StepExecutionResult.Ok(description, new Dictionary<string, string> { ["waitedSeconds"] = ((int)delay.TotalSeconds).ToString() });
    }
}
