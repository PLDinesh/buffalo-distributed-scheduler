using System.Diagnostics;
using System.Runtime.InteropServices;
using Scheduler.Shared.Messaging;

namespace Scheduler.Agent.Services;

public sealed class AgentCapabilityDetector
{
    public async Task<AgentCapabilities> DetectAsync(CancellationToken ct = default)
    {
        var osPlatform = OperatingSystem.IsWindows()
            ? "Windows"
            : OperatingSystem.IsLinux()
                ? "Linux"
                : RuntimeInformation.OSDescription;

        var arch = RuntimeInformation.OSArchitecture.ToString();

        var sdksOutput = await ProbeAsync("dotnet", ["--list-sdks"], ct);
        var sdks = sdksOutput is null
            ? Array.Empty<string>()
            : sdksOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var python = await ProbeAsync("python3", ["--version"], ct) ?? await ProbeAsync("python", ["--version"], ct);
        var node = await ProbeAsync("node", ["--version"], ct);

        string? powershell = null;
        string? bash = null;

        if (OperatingSystem.IsWindows())
        {
            powershell = await ProbeAsync("pwsh", ["-NoProfile", "-Command", "$PSVersionTable.PSVersion.ToString()"], ct)
                         ?? await ProbeAsync("powershell", ["-NoProfile", "-Command", "$PSVersionTable.PSVersion.ToString()"], ct);
        }
        else if (OperatingSystem.IsLinux())
        {
            bash = await ProbeAsync("bash", ["--version"], ct);
            if (bash is not null)
            {
                bash = bash.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            }
        }

        return new AgentCapabilities(osPlatform, arch, sdks, python, node, powershell, bash);
    }

    private static async Task<string?> ProbeAsync(string fileName, IReadOnlyList<string> args, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            var output = await process.StandardOutput.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            if (process.ExitCode != 0)
            {
                return null;
            }

            var trimmed = output.Trim();
            return string.IsNullOrEmpty(trimmed) ? null : trimmed;
        }
        catch
        {
            return null;
        }
    }
}
