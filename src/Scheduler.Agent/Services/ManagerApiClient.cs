using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Scheduler.Agent.Storage;
using Scheduler.Shared.Messaging;

namespace Scheduler.Agent.Services;

public interface IManagerApiClient
{
    Task<bool> RegisterAgentAsync(AgentRegistrationRequest request, CancellationToken ct = default);
    Task<bool> SendHeartbeatAsync(AgentHeartbeatMessage heartbeat, CancellationToken ct = default);
    Task<bool> SubmitReceiptAsync(Guid runId, Guid stepRunId, string receiptJson, CancellationToken ct = default);
    Task<bool> UploadLogChunkAsync(PendingLogChunkRow chunk, CancellationToken ct = default);
}

public sealed class ManagerApiClient(HttpClient httpClient, ILogger<ManagerApiClient> logger) : IManagerApiClient
{
    public async Task<bool> RegisterAgentAsync(AgentRegistrationRequest request, CancellationToken ct = default)
    {
        try
        {
            var response = await httpClient.PostAsJsonAsync("/api/agents/register", request, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to register agent {AgentId} with Manager.", request.AgentId);
            return false;
        }
    }

    public async Task<bool> SendHeartbeatAsync(AgentHeartbeatMessage heartbeat, CancellationToken ct = default)
    {
        try
        {
            var response = await httpClient.PostAsJsonAsync($"/api/agents/{heartbeat.AgentId}/heartbeat", heartbeat, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Heartbeat to Manager failed for agent {AgentId}.", heartbeat.AgentId);
            return false;
        }
    }

    public async Task<bool> SubmitReceiptAsync(Guid runId, Guid stepRunId, string receiptJson, CancellationToken ct = default)
    {
        try
        {
            using var content = new StringContent(receiptJson);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            var response = await httpClient.PostAsync($"/api/runs/{runId}/steps/{stepRunId}/receipt", content, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to submit receipt for step run {StepRunId}; will retry from SQLite outbox.", stepRunId);
            return false;
        }
    }

    public async Task<bool> UploadLogChunkAsync(PendingLogChunkRow chunk, CancellationToken ct = default)
    {
        try
        {
            using var content = new ByteArrayContent(chunk.Data);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"/api/runs/{chunk.RunId}/steps/{chunk.StepRunId}/logs/chunks" +
                $"?chunkIndex={chunk.ChunkIndex}&totalChunks={chunk.TotalChunks}" +
                $"&sha256={Uri.EscapeDataString(chunk.Sha256Checksum)}&isFinal={chunk.IsFinal.ToString().ToLowerInvariant()}")
            {
                Content = content
            };

            var response = await httpClient.SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to upload log chunk {ChunkIndex} for step run {StepRunId}; will retry.", chunk.ChunkIndex, chunk.StepRunId);
            return false;
        }
    }

    public static Guid ExtractRunIdFromReceiptJson(string receiptJson)
    {
        using var doc = JsonDocument.Parse(receiptJson);
        return doc.RootElement.TryGetProperty("runId", out var prop) || doc.RootElement.TryGetProperty("RunId", out prop)
            ? prop.GetGuid()
            : Guid.Empty;
    }
}
