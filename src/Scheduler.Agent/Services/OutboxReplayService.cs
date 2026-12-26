using Microsoft.Extensions.Options;
using Scheduler.Agent.Options;
using Scheduler.Agent.Storage;

namespace Scheduler.Agent.Services;

public sealed class OutboxReplayService(
    AgentLocalStore store,
    IManagerApiClient managerApi,
    IOptions<AgentOptions> options,
    ILogger<OutboxReplayService> logger) : BackgroundService
{
    public async Task<(int ReceiptsDelivered, int ChunksUploaded)> ReplayPendingAsync(CancellationToken ct = default)
    {
        var receiptsDelivered = 0;
        var chunksUploaded = 0;

        // Upload pending log chunks first so logs are available as receipts finalize
        var pendingChunks = await store.GetPendingLogChunksAsync(limit: 50, ct);
        foreach (var chunk in pendingChunks)
        {
            var uploaded = await managerApi.UploadLogChunkAsync(chunk, ct);
            if (!uploaded)
            {
                break; // Manager likely unreachable; retry next cycle
            }

            await store.MarkLogChunkUploadedAsync(chunk.Id, ct);
            chunksUploaded++;
        }

        // Replay status receipts strictly in seq_id order
        var pendingReceipts = await store.GetPendingReceiptsAsync(limit: 100, ct);
        foreach (var receipt in pendingReceipts)
        {
            var runId = ManagerApiClient.ExtractRunIdFromReceiptJson(receipt.PayloadJson);
            var ok = await managerApi.SubmitReceiptAsync(runId, receipt.StepRunId, receipt.PayloadJson, ct);
            if (!ok)
            {
                // Stop immediately to preserve strict FIFO ordering on reconnect
                break;
            }

            await store.MarkReceiptDeliveredAsync(receipt.SeqId, ct);
            receiptsDelivered++;
        }

        if (receiptsDelivered > 0 || chunksUploaded > 0)
        {
            logger.LogInformation("Outbox replay delivered {Receipts} receipts and uploaded {Chunks} log chunks.", receiptsDelivered, chunksUploaded);
        }

        return (receiptsDelivered, chunksUploaded);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.OutboxReplayIntervalSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReplayPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error during SQLite outbox replay cycle.");
            }

            await Task.Delay(interval, stoppingToken);
        }
    }
}
