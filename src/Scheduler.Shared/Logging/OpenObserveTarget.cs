using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using NLog;
using NLog.Targets;
using Scheduler.Shared.Security;

namespace Scheduler.Shared.Logging;

public sealed record OpenObserveLogRecord(
    [property: JsonPropertyName("_timestamp")] long TimestampMicroseconds,
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("service")] string Service,
    [property: JsonPropertyName("logger")] string Logger,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("exception")] string? Exception,
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("run_id")] string? RunId,
    [property: JsonPropertyName("step_run_id")] string? StepRunId,
    [property: JsonPropertyName("agent_id")] string? AgentId,
    [property: JsonPropertyName("trace_id")] string? TraceId);

[Target("OpenObserve")]
public sealed class OpenObserveTarget : Target
{
    private readonly OpenObserveOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Channel<OpenObserveLogRecord> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _flushLoop;
    private readonly string _ingestUrl;
    private readonly string _hostName = Environment.MachineName;

    public OpenObserveTarget(OpenObserveOptions options, HttpMessageHandler? handler = null, bool startBackgroundLoop = true)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _ingestUrl = $"{options.Endpoint.TrimEnd('/')}/api/{Uri.EscapeDataString(options.Organization)}/{Uri.EscapeDataString(options.Stream)}/_json";

        if (handler is not null)
        {
            _httpClient = new HttpClient(handler);
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            _ownsHttpClient = true;
        }

        var basicBytes = Encoding.UTF8.GetBytes($"{options.Username}:{options.Password}");
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(basicBytes));

        _channel = Channel.CreateBounded<OpenObserveLogRecord>(new BoundedChannelOptions(10_000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _flushLoop = startBackgroundLoop ? Task.Run(() => RunFlushLoopAsync(_cts.Token)) : Task.CompletedTask;
    }

    protected override void Write(LogEventInfo logEvent)
    {
        var timestampUs = new DateTimeOffset(logEvent.TimeStamp.ToUniversalTime()).ToUnixTimeMilliseconds() * 1000L;
        var message = SecretRedactor.Redact(logEvent.FormattedMessage);
        var exception = logEvent.Exception is null ? null : SecretRedactor.Redact(logEvent.Exception.ToString());

        var record = new OpenObserveLogRecord(
            TimestampMicroseconds: timestampUs,
            Level: logEvent.Level.Name.ToUpperInvariant(),
            Service: _options.ServiceName,
            Logger: logEvent.LoggerName ?? string.Empty,
            Message: message,
            Exception: exception,
            Host: _hostName,
            RunId: GetScopeValue("RunId"),
            StepRunId: GetScopeValue("StepRunId"),
            AgentId: GetScopeValue("AgentId"),
            TraceId: GetScopeValue("TraceId"));

        _channel.Writer.TryWrite(record);
    }

    public async Task<int> FlushBatchAsync(CancellationToken ct = default)
    {
        var batch = new List<OpenObserveLogRecord>(_options.BatchSize);
        while (batch.Count < _options.BatchSize && _channel.Reader.TryRead(out var record))
        {
            batch.Add(record);
        }

        if (batch.Count == 0)
        {
            return 0;
        }

        try
        {
            var json = JsonSerializer.Serialize(batch);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync(_ingestUrl, content, ct);
        }
        catch
        {
            // Never block or crash the host process if OpenObserve is temporarily unreachable.
        }

        return batch.Count;
    }

    private async Task RunFlushLoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.FlushIntervalSeconds));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await FlushBatchAsync(ct);
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Keep flush loop alive
            }
        }
    }

    private static string? GetScopeValue(string key)
    {
        if (ScopeContext.TryGetProperty(key, out var val) && val is not null)
        {
            return val.ToString();
        }

        return null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts.Cancel();
            try { _flushLoop.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }

        base.Dispose(disposing);
    }
}
