using System.Text.Json;
using Scheduler.Executors.Core;

namespace Scheduler.Executors.Scripts;

public sealed class EchoStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["echo", "noop"];

    public Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        string message = $"Executed step '{context.StepKey}'.";
        try
        {
            using var doc = JsonDocument.Parse(context.InputsJson);
            if (doc.RootElement.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
            {
                message = msgProp.GetString() ?? message;
            }
        }
        catch
        {
            // Keep default message
        }

        return Task.FromResult(StepExecutionResult.Ok(
            logOutput: $"[{DateTime.UtcNow:O}] {message}",
            outputs: new Dictionary<string, string> { ["last_message"] = message }));
    }
}

public sealed class WindowsScriptExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["powershell", "cmd", "executable", "dotnet_exe"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return StepExecutionResult.Fail($"Step type '{context.StepType}' is Windows-only and cannot run on this OS.");
        }

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var root = doc.RootElement;
        var script = root.TryGetProperty("script", out var s) ? s.GetString() ?? string.Empty : string.Empty;
        var executable = root.TryGetProperty("executable", out var e) ? e.GetString() ?? string.Empty : string.Empty;
        var args = root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList()
            : [];

        ProcessRunResult result;
        switch (context.StepType.ToLowerInvariant())
        {
            case "powershell":
            {
                var scriptPath = Path.Combine(context.WorkspaceDirectory, $"{context.StepKey}.ps1");
                await File.WriteAllTextAsync(scriptPath, script, ct);
                var shell = "pwsh";
                try
                {
                    result = await ProcessRunner.RunAsync(shell, ["-NoProfile", "-NonInteractive", "-File", scriptPath], context.WorkspaceDirectory, context.Variables, context.TimeoutSeconds, ct);
                }
                catch
                {
                    result = await ProcessRunner.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath], context.WorkspaceDirectory, context.Variables, context.TimeoutSeconds, ct);
                }
                break;
            }
            case "cmd":
            {
                var scriptPath = Path.Combine(context.WorkspaceDirectory, $"{context.StepKey}.cmd");
                await File.WriteAllTextAsync(scriptPath, script, ct);
                result = await ProcessRunner.RunAsync("cmd.exe", ["/c", scriptPath], context.WorkspaceDirectory, context.Variables, context.TimeoutSeconds, ct);
                break;
            }
            case "dotnet_exe":
            {
                var cmdArgs = new List<string> { executable };
                cmdArgs.AddRange(args);
                result = await ProcessRunner.RunAsync("dotnet", cmdArgs, context.WorkspaceDirectory, context.Variables, context.TimeoutSeconds, ct);
                break;
            }
            default:
                result = await ProcessRunner.RunAsync(executable, args, context.WorkspaceDirectory, context.Variables, context.TimeoutSeconds, ct);
                break;
        }

        var log = $"{result.StdOut}\n{result.StdErr}".Trim();
        if (result.TimedOut)
        {
            return StepExecutionResult.Fail($"Step timed out after {context.TimeoutSeconds}s.", -1, log);
        }

        return result.ExitCode == 0
            ? StepExecutionResult.Ok(log)
            : StepExecutionResult.Fail($"Process exited with code {result.ExitCode}.", result.ExitCode, log);
    }
}

public sealed class LinuxScriptExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["bash", "shell"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux())
        {
            return StepExecutionResult.Fail($"Step type '{context.StepType}' is Linux-only and cannot run on this OS.");
        }

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var script = doc.RootElement.TryGetProperty("script", out var s) ? s.GetString() ?? string.Empty : string.Empty;

        var scriptPath = Path.Combine(context.WorkspaceDirectory, $"{context.StepKey}.sh");
        await File.WriteAllTextAsync(scriptPath, script.Replace("\r\n", "\n"), ct);

        var shell = string.Equals(context.StepType, "shell", StringComparison.OrdinalIgnoreCase) ? "/bin/sh" : "/bin/bash";
        var result = await ProcessRunner.RunAsync(shell, [scriptPath], context.WorkspaceDirectory, context.Variables, context.TimeoutSeconds, ct);

        var log = $"{result.StdOut}\n{result.StdErr}".Trim();
        if (result.TimedOut)
        {
            return StepExecutionResult.Fail($"Step timed out after {context.TimeoutSeconds}s.", -1, log);
        }

        return result.ExitCode == 0
            ? StepExecutionResult.Ok(log)
            : StepExecutionResult.Fail($"Shell exited with code {result.ExitCode}.", result.ExitCode, log);
    }
}
