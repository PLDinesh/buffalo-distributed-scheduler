using Scheduler.Agent.Services;
using Scheduler.Executors.Core;
using Scheduler.Shared.Messaging;
using Xunit;

namespace Scheduler.Agent.Tests;

public sealed class MilestoneBExecutorTests
{
    [Fact]
    public async Task WaitStepExecutor_CanBeCancelled()
    {
        var executor = new WaitStepExecutor();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var ctx = new StepExecutionContext(
            Guid.NewGuid(), Guid.NewGuid(), "wait_step", "wait", """{"seconds":30}""",
            new Dictionary<string, string>(), Path.GetTempPath(), 60, []);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteAsync(ctx, cts.Token));
    }

    [Fact]
    public void ApplyOutcomeRules_SupportsCustomExitCodesAndLogRegex()
    {
        var dispatch = new StepDispatchMessage(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "step", "echo", 1, 60, "{}",
            new Dictionary<string, string>(),
            SuccessExitCodes: "0,2-4",
            LogMatchPattern: "FATAL_ERR",
            LogMatchIndicatesFailure: true);

        var okByCode = StepExecutionCoordinator.ApplyOutcomeRules(dispatch, new StepExecutionResult(false, 3, "all good"));
        Assert.True(okByCode.Success);

        var failedByLog = StepExecutionCoordinator.ApplyOutcomeRules(dispatch, new StepExecutionResult(true, 0, "found FATAL_ERR in output"));
        Assert.False(failedByLog.Success);
    }
}
