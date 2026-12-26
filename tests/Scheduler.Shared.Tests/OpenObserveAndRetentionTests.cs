using System.Net;
using System.Text;
using NLog;
using Scheduler.Shared.Logging;
using Xunit;

namespace Scheduler.Shared.Tests;

public sealed class OpenObserveAndRetentionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"oo-ret-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task OpenObserveTarget_SendsBatchedRedactedJsonWithBasicAuth()
    {
        HttpRequestMessage? capturedReq = null;
        string? capturedBody = null;

        var handler = new CaptureHandler(async req =>
        {
            capturedReq = req;
            capturedBody = req.Content is null ? null : await req.Content.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var opts = new OpenObserveOptions
        {
            Enabled = true,
            Endpoint = "http://localhost:5080",
            Organization = "default",
            Stream = "scheduler-logs",
            Username = "root@scheduler.local",
            Password = "pw",
            ServiceName = "Scheduler.Manager",
            BatchSize = 10
        };

        using var target = new OpenObserveTarget(opts, handler, startBackgroundLoop: false) { Name = "oo" };
        using var logFactory = new LogFactory();
        var config = new NLog.Config.LoggingConfiguration();
        config.AddTarget(target);
        config.AddRuleForAllLevels(target);
        logFactory.Configuration = config;

        var logger = logFactory.GetLogger("Scheduler.Manager.Test");
        logger.Info("Connected Password=SuperSecretPassword; ok");

        var sent = await target.FlushBatchAsync();

        Assert.Equal(1, sent);
        Assert.NotNull(capturedReq);
        Assert.Equal("http://localhost:5080/api/default/scheduler-logs/_json", capturedReq!.RequestUri?.ToString());
        Assert.Equal("Basic", capturedReq.Headers.Authorization?.Scheme);
        Assert.NotNull(capturedBody);
        Assert.Contains("Scheduler.Manager", capturedBody);
        Assert.DoesNotContain("SuperSecretPassword", capturedBody);
        Assert.Contains("[REDACTED]", capturedBody);
    }

    [Fact]
    public void LogRetentionEnforcer_DeletesExpiredFilesAndEnforcesMaxTotalBytes()
    {
        Directory.CreateDirectory(_tempDir);
        var now = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

        string WriteLog(string name, int bytes, DateTime lastWriteUtc)
        {
            var path = Path.Combine(_tempDir, name);
            File.WriteAllBytes(path, new byte[bytes]);
            File.SetLastWriteTimeUtc(path, lastWriteUtc);
            return path;
        }

        var expired = WriteLog("old.log", 512, now.AddDays(-10));
        var oldWithinAge = WriteLog("recent-1.log", 1200, now.AddDays(-3));
        var newest = WriteLog("recent-2.log", 1200, now.AddDays(-1));

        var result = LogRetentionEnforcer.Enforce(_tempDir, maxDays: 7, maxTotalBytes: 2048, utcNowOverride: now);

        Assert.Equal(1, result.DeletedByAge);
        Assert.Equal(1, result.DeletedBySize);
        Assert.True(result.RemainingBytes <= 2048);
        Assert.False(File.Exists(expired));
        Assert.False(File.Exists(oldWithinAge));
        Assert.True(File.Exists(newest));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
