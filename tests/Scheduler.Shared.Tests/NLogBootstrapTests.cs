using Scheduler.Shared.Logging;
using Xunit;

namespace Scheduler.Shared.Tests;

public sealed class NLogBootstrapTests
{
    [Fact]
    public void EnsureLogDirectory_CreatesLogsFolder()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"nlog-test-{Guid.NewGuid():N}");
        try
        {
            var logsDir = NLogBootstrap.EnsureLogDirectory(tempRoot);
            Assert.True(Directory.Exists(logsDir));
            Assert.Equal(Path.Combine(tempRoot, "logs"), logsDir);
            Assert.Contains("RunId=", NLogBootstrap.StructuredLayout);
            Assert.Contains("StepRunId=", NLogBootstrap.StructuredLayout);
            Assert.Contains("AgentId=", NLogBootstrap.StructuredLayout);
            Assert.Contains("TraceId=", NLogBootstrap.StructuredLayout);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }
}
