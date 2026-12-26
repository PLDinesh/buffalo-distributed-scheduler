using System.Text.Json;
using Scheduler.Executors.Core;
using Scheduler.Shared.Messaging;

namespace Scheduler.Executors.Languages;

public static class CSharpRuntimePolicy
{
    public static readonly HashSet<string> AllowedTargetFrameworks = new(StringComparer.OrdinalIgnoreCase)
    {
        "net10.0",
        "net11.0"
    };

    public static void EnsureAllowed(string targetFramework)
    {
        if (!AllowedTargetFrameworks.Contains(targetFramework))
        {
            throw new NotSupportedException(
                $"Unsupported .NET target framework '{targetFramework}'. Only net10.0 and net11.0 are permitted.");
        }
    }
}

public sealed class EnvironmentProvisioner
{
    public async Task<ProvisioningResult> ProvisionAsync(
        string workspacesRoot,
        ProvisioningRequest request,
        int timeoutSeconds = 300,
        CancellationToken ct = default)
    {
        var diagnostics = new List<string>();
        var workspacePath = Path.Combine(workspacesRoot, SanitizeName(request.WorkspaceName));
        Directory.CreateDirectory(workspacePath);

        foreach (var (fileName, content) in request.Files)
        {
            var safeFileName = Path.GetFileName(fileName);
            await File.WriteAllTextAsync(Path.Combine(workspacePath, safeFileName), content, ct);
        }

        switch (request.Runtime.ToLowerInvariant())
        {
            case "python":
                return await ProvisionPythonAsync(workspacePath, request, diagnostics, timeoutSeconds, ct);
            case "nodejs":
            case "node":
                return await ProvisionNodeAsync(workspacePath, request, diagnostics, timeoutSeconds, ct);
            case "csharp":
            case "dotnet":
                return await ProvisionCSharpAsync(workspacePath, request, diagnostics, timeoutSeconds, ct);
            default:
                return new ProvisioningResult(false, request.Runtime, workspacePath, "", "", [$"Unsupported runtime '{request.Runtime}'."], $"Unsupported runtime '{request.Runtime}'.");
        }
    }

    private static async Task<ProvisioningResult> ProvisionPythonAsync(string workspacePath, ProvisioningRequest request, List<string> diagnostics, int timeoutSeconds, CancellationToken ct)
    {
        var pythonExe = OperatingSystem.IsWindows() ? "python" : "python3";
        var venvPath = Path.Combine(workspacePath, ".venv");

        ProcessRunResult venvResult;
        try
        {
            venvResult = await ProcessRunner.RunAsync(pythonExe, ["-m", "venv", venvPath], workspacePath, null, timeoutSeconds, ct);
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Python runtime '{pythonExe}' is not installed or not on PATH: {ex.Message}");
            return new ProvisioningResult(false, "python", workspacePath, "", ex.Message, diagnostics, "Python runtime not found.");
        }

        if (venvResult.ExitCode != 0)
        {
            diagnostics.Add($"Failed to create Python venv (exit {venvResult.ExitCode}).");
            return new ProvisioningResult(false, "python", workspacePath, venvResult.StdOut, venvResult.StdErr, diagnostics, "Failed to create Python virtual environment.");
        }

        var pipExe = OperatingSystem.IsWindows()
            ? Path.Combine(venvPath, "Scripts", "pip.exe")
            : Path.Combine(venvPath, "bin", "pip");

        var reqFile = Path.Combine(workspacePath, "requirements.txt");
        if (File.Exists(reqFile))
        {
            var pipResult = await ProcessRunner.RunAsync(pipExe, ["install", "-r", reqFile], workspacePath, null, timeoutSeconds, ct);
            if (pipResult.ExitCode != 0)
            {
                diagnostics.Add($"pip install failed (exit {pipResult.ExitCode}).");
                return new ProvisioningResult(false, "python", workspacePath, pipResult.StdOut, pipResult.StdErr, diagnostics, "pip install failed.");
            }

            diagnostics.Add("Python venv created and requirements.txt installed.");
            return new ProvisioningResult(true, "python", workspacePath, pipResult.StdOut, pipResult.StdErr, diagnostics);
        }

        diagnostics.Add("Python venv created (no requirements.txt provided).");
        return new ProvisioningResult(true, "python", workspacePath, venvResult.StdOut, venvResult.StdErr, diagnostics);
    }

    private static async Task<ProvisioningResult> ProvisionNodeAsync(string workspacePath, ProvisioningRequest request, List<string> diagnostics, int timeoutSeconds, CancellationToken ct)
    {
        var npmExe = OperatingSystem.IsWindows() ? "npm.cmd" : "npm";
        try
        {
            var install = await ProcessRunner.RunAsync(npmExe, ["install", "--no-audit", "--no-fund"], workspacePath, null, timeoutSeconds, ct);
            if (install.ExitCode != 0)
            {
                diagnostics.Add($"npm install failed (exit {install.ExitCode}).");
                return new ProvisioningResult(false, "nodejs", workspacePath, install.StdOut, install.StdErr, diagnostics, "npm install failed.");
            }

            diagnostics.Add("Node.js dependencies installed successfully.");
            return new ProvisioningResult(true, "nodejs", workspacePath, install.StdOut, install.StdErr, diagnostics);
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Node.js/npm is not installed or not on PATH: {ex.Message}");
            return new ProvisioningResult(false, "nodejs", workspacePath, "", ex.Message, diagnostics, "Node.js/npm not found.");
        }
    }

    private static async Task<ProvisioningResult> ProvisionCSharpAsync(string workspacePath, ProvisioningRequest request, List<string> diagnostics, int timeoutSeconds, CancellationToken ct)
    {
        var tfm = string.IsNullOrWhiteSpace(request.Version) ? "net11.0" : request.Version;
        if (!CSharpRuntimePolicy.AllowedTargetFrameworks.Contains(tfm))
        {
            var msg = $"Unsupported .NET target framework '{tfm}'. Only net10.0 and net11.0 are permitted.";
            diagnostics.Add(msg);
            return new ProvisioningResult(false, "csharp", workspacePath, "", msg, diagnostics, msg);
        }

        var packageRefs = request.NuGetPackages is null
            ? string.Empty
            : string.Join("\n", request.NuGetPackages.Select(p =>
            {
                var parts = p.Split(':', 2);
                return parts.Length == 2
                    ? $"    <PackageReference Include=\"{parts[0]}\" Version=\"{parts[1]}\" />"
                    : $"    <PackageReference Include=\"{parts[0]}\" Version=\"*\" />";
            }));

        var csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>{tfm}</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
            {packageRefs}
              </ItemGroup>
            </Project>
            """;
        await File.WriteAllTextAsync(Path.Combine(workspacePath, "ScriptTask.csproj"), csproj, ct);

        try
        {
            var restore = await ProcessRunner.RunAsync("dotnet", ["restore"], workspacePath, null, timeoutSeconds, ct);
            if (restore.ExitCode != 0)
            {
                diagnostics.Add($"dotnet restore failed (exit {restore.ExitCode}).");
                return new ProvisioningResult(false, "csharp", workspacePath, restore.StdOut, restore.StdErr, diagnostics, "dotnet restore failed.");
            }

            diagnostics.Add($".NET {tfm} project restored successfully.");
            return new ProvisioningResult(true, "csharp", workspacePath, restore.StdOut, restore.StdErr, diagnostics);
        }
        catch (Exception ex)
        {
            diagnostics.Add($".NET SDK is not installed or not on PATH: {ex.Message}");
            return new ProvisioningResult(false, "csharp", workspacePath, "", ex.Message, diagnostics, ".NET SDK not found.");
        }
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }
}

public sealed class PythonStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["python"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var root = doc.RootElement;
        var script = root.TryGetProperty("script", out var s) ? s.GetString() ?? string.Empty : string.Empty;
        var venvPath = root.TryGetProperty("venvPath", out var v) ? v.GetString() : null;

        var scriptPath = Path.Combine(context.WorkspaceDirectory, $"{context.StepKey}.py");
        await File.WriteAllTextAsync(scriptPath, script, ct);

        string pythonExe;
        if (!string.IsNullOrWhiteSpace(venvPath))
        {
            pythonExe = OperatingSystem.IsWindows()
                ? Path.Combine(venvPath, "Scripts", "python.exe")
                : Path.Combine(venvPath, "bin", "python");
        }
        else
        {
            pythonExe = OperatingSystem.IsWindows() ? "python" : "python3";
        }

        var result = await ProcessRunner.RunAsync(pythonExe, [scriptPath], context.WorkspaceDirectory, context.Variables, context.TimeoutSeconds, ct);
        var log = $"{result.StdOut}\n{result.StdErr}".Trim();
        return result.ExitCode == 0 && !result.TimedOut
            ? StepExecutionResult.Ok(log)
            : StepExecutionResult.Fail(result.TimedOut ? "Python step timed out." : $"Python exited with code {result.ExitCode}.", result.ExitCode, log);
    }
}

public sealed class NodeStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["nodejs", "node"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var script = doc.RootElement.TryGetProperty("script", out var s) ? s.GetString() ?? string.Empty : string.Empty;

        var scriptPath = Path.Combine(context.WorkspaceDirectory, $"{context.StepKey}.mjs");
        await File.WriteAllTextAsync(scriptPath, script, ct);

        var result = await ProcessRunner.RunAsync("node", [scriptPath], context.WorkspaceDirectory, context.Variables, context.TimeoutSeconds, ct);
        var log = $"{result.StdOut}\n{result.StdErr}".Trim();
        return result.ExitCode == 0 && !result.TimedOut
            ? StepExecutionResult.Ok(log)
            : StepExecutionResult.Fail(result.TimedOut ? "Node.js step timed out." : $"Node.js exited with code {result.ExitCode}.", result.ExitCode, log);
    }
}

public sealed class CSharpStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["csharp"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var root = doc.RootElement;
        var code = root.TryGetProperty("code", out var c) ? c.GetString() ?? string.Empty : string.Empty;
        var tfm = root.TryGetProperty("targetFramework", out var t) ? t.GetString() ?? "net11.0" : "net11.0";

        // Strictly allow ONLY net10.0 or net11.0
        CSharpRuntimePolicy.EnsureAllowed(tfm);

        var packages = root.TryGetProperty("nugetPackages", out var p) && p.ValueKind == JsonValueKind.Array
            ? p.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
            : [];

        var provisioner = new EnvironmentProvisioner();
        var prov = await provisioner.ProvisionAsync(
            Path.GetDirectoryName(context.WorkspaceDirectory) ?? context.WorkspaceDirectory,
            new ProvisioningRequest("csharp", Path.GetFileName(context.WorkspaceDirectory), tfm, new Dictionary<string, string> { ["Program.cs"] = code }, packages),
            context.TimeoutSeconds,
            ct);

        if (!prov.Success)
        {
            return StepExecutionResult.Fail(prov.ErrorMessage ?? "C# provisioning failed.", -1, $"{prov.StdOut}\n{prov.StdErr}".Trim());
        }

        var run = await ProcessRunner.RunAsync("dotnet", ["run", "--no-restore"], prov.WorkspacePath, context.Variables, context.TimeoutSeconds, ct);
        var log = $"{run.StdOut}\n{run.StdErr}".Trim();
        return run.ExitCode == 0 && !run.TimedOut
            ? StepExecutionResult.Ok(log)
            : StepExecutionResult.Fail(run.TimedOut ? "C# step timed out." : $"C# step exited with code {run.ExitCode}.", run.ExitCode, log);
    }
}
