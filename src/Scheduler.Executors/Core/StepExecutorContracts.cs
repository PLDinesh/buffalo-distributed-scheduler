namespace Scheduler.Executors.Core;

public sealed record StepExecutionContext(
    Guid RunId,
    Guid StepRunId,
    string StepKey,
    string StepType,
    string InputsJson,
    IReadOnlyDictionary<string, string> Variables,
    string WorkspaceDirectory,
    int TimeoutSeconds,
    IReadOnlyList<string> SecretsToRedact);

public sealed record StepExecutionResult(
    bool Success,
    int ExitCode,
    string LogOutput,
    string? ErrorMessage = null,
    Dictionary<string, string>? Outputs = null)
{
    public static StepExecutionResult Ok(string logOutput = "", Dictionary<string, string>? outputs = null) =>
        new(true, 0, logOutput, null, outputs);

    public static StepExecutionResult Fail(string errorMessage, int exitCode = 1, string logOutput = "") =>
        new(false, exitCode, string.IsNullOrEmpty(logOutput) ? errorMessage : logOutput, errorMessage);
}

public interface IStepExecutor
{
    IReadOnlyCollection<string> SupportedStepTypes { get; }
    Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default);
}

public sealed class StepExecutorRegistry
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
    private readonly Dictionary<string, IStepExecutor> _executors = new(StringComparer.OrdinalIgnoreCase);

    public StepExecutorRegistry(IEnumerable<IStepExecutor> executors)
    {
        foreach (var executor in executors)
        {
            foreach (var type in executor.SupportedStepTypes)
            {
                _executors[type] = executor;
                Logger.Debug("Registered step executor {Executor} for step type '{StepType}'.", executor.GetType().Name, type);
            }
        }
    }

    public IStepExecutor Get(string stepType)
    {
        if (_executors.TryGetValue(stepType, out var executor))
        {
            return executor;
        }

        Logger.Warn("No step executor registered for step type '{StepType}'.", stepType);
        throw new NotSupportedException($"No step executor registered for step type '{stepType}'.");
    }

    public bool TryGet(string stepType, out IStepExecutor? executor) =>
        _executors.TryGetValue(stepType, out executor);

    public IReadOnlyCollection<string> RegisteredStepTypes => _executors.Keys;
}
