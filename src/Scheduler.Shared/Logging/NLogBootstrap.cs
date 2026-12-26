using NLog;
using NLog.Config;

namespace Scheduler.Shared.Logging;

public static class NLogBootstrap
{
    public const string StructuredLayout =
        "${longdate}|${level:uppercase=true}|${logger}|RunId=${scopeproperty:RunId}|StepRunId=${scopeproperty:StepRunId}|AgentId=${scopeproperty:AgentId}|TraceId=${scopeproperty:TraceId}|${message}${onexception:inner= ${exception:format=tostring}}";

    public static string EnsureLogDirectory(string? baseDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        var logsDir = Path.Combine(root, "logs");
        Directory.CreateDirectory(logsDir);
        return logsDir;
    }

    public static void ConfigureOpenObserveAndRetention(string serviceName, string? baseDirectory = null)
    {
        var logsDir = EnsureLogDirectory(baseDirectory);
        var retention = LogRetentionOptions.FromEnvironment();
        LogRetentionEnforcer.Enforce(logsDir, retention.MaxDays, retention.MaxTotalBytes);

        var ooOptions = OpenObserveOptions.FromEnvironment(serviceName);
        if (!ooOptions.Enabled)
        {
            return;
        }

        var config = LogManager.Configuration ?? new LoggingConfiguration();
        const string targetName = "openobserve";

        if (config.FindTargetByName(targetName) is not null)
        {
            return;
        }

        var target = new OpenObserveTarget(ooOptions) { Name = targetName };
        config.AddTarget(target);
        config.AddRule(LogLevel.Info, LogLevel.Fatal, target, "Scheduler.*");
        config.AddRule(LogLevel.Warn, LogLevel.Fatal, target, "*");

        LogManager.Configuration = config;
        LogManager.ReconfigExistingLoggers();
    }
}
