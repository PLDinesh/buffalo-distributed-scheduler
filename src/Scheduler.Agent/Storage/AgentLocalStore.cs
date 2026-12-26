using Microsoft.Data.Sqlite;

namespace Scheduler.Agent.Storage;

public sealed record PendingReceiptRow(long SeqId, string IdempotencyKey, Guid StepRunId, string PayloadJson);

public sealed record PendingLogChunkRow(
    long Id,
    Guid RunId,
    Guid StepRunId,
    int ChunkIndex,
    int TotalChunks,
    string Sha256Checksum,
    bool IsFinal,
    byte[] Data);

public sealed class AgentLocalStore : IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public AgentLocalStore(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS step_assignments (
                step_run_id TEXT PRIMARY KEY,
                run_id TEXT NOT NULL,
                step_key TEXT NOT NULL,
                status TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                received_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS outbox_receipts (
                seq_id INTEGER PRIMARY KEY AUTOINCREMENT,
                idempotency_key TEXT NOT NULL UNIQUE,
                step_run_id TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                delivered INTEGER NOT NULL DEFAULT 0,
                created_at_utc TEXT NOT NULL,
                delivered_at_utc TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS pending_log_chunks (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                run_id TEXT NOT NULL,
                step_run_id TEXT NOT NULL,
                chunk_index INTEGER NOT NULL,
                total_chunks INTEGER NOT NULL,
                sha256_checksum TEXT NOT NULL,
                is_final INTEGER NOT NULL,
                chunk_data BLOB NOT NULL,
                uploaded INTEGER NOT NULL DEFAULT 0,
                UNIQUE(step_run_id, chunk_index)
            );
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<string> GetJournalModeAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        var result = await cmd.ExecuteScalarAsync(ct);
        return result?.ToString()?.ToLowerInvariant() ?? string.Empty;
    }

    public async Task SaveAssignmentAsync(Guid runId, Guid stepRunId, string stepKey, string status, string payloadJson, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var now = DateTime.UtcNow.ToString("O");
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO step_assignments (step_run_id, run_id, step_key, status, payload_json, received_at_utc, updated_at_utc)
                VALUES ($stepRunId, $runId, $stepKey, $status, $payload, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$stepRunId", stepRunId.ToString());
            cmd.Parameters.AddWithValue("$runId", runId.ToString());
            cmd.Parameters.AddWithValue("$stepKey", stepKey);
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$payload", payloadJson);
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateAssignmentStatusAsync(Guid stepRunId, string status, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE step_assignments SET status = $status, updated_at_utc = $now WHERE step_run_id = $stepRunId;
                """;
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$stepRunId", stepRunId.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task EnqueueReceiptAsync(string idempotencyKey, Guid stepRunId, string payloadJson, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO outbox_receipts (idempotency_key, step_run_id, payload_json, delivered, created_at_utc)
                VALUES ($idemKey, $stepRunId, $payload, 0, $now);
                """;
            cmd.Parameters.AddWithValue("$idemKey", idempotencyKey);
            cmd.Parameters.AddWithValue("$stepRunId", stepRunId.ToString());
            cmd.Parameters.AddWithValue("$payload", payloadJson);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<PendingReceiptRow>> GetPendingReceiptsAsync(int limit = 100, CancellationToken ct = default)
    {
        var results = new List<PendingReceiptRow>();
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT seq_id, idempotency_key, step_run_id, payload_json
            FROM outbox_receipts
            WHERE delivered = 0
            ORDER BY seq_id ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new PendingReceiptRow(
                reader.GetInt64(0),
                reader.GetString(1),
                Guid.Parse(reader.GetString(2)),
                reader.GetString(3)));
        }

        return results;
    }

    public async Task MarkReceiptDeliveredAsync(long seqId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE outbox_receipts SET delivered = 1, delivered_at_utc = $now WHERE seq_id = $seqId;";
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$seqId", seqId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task SavePendingLogChunksAsync(
        Guid runId,
        Guid stepRunId,
        IEnumerable<Scheduler.Shared.Logging.LogChunkData> chunks,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

            foreach (var chunk in chunks)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR IGNORE INTO pending_log_chunks
                    (run_id, step_run_id, chunk_index, total_chunks, sha256_checksum, is_final, chunk_data, uploaded)
                    VALUES ($runId, $stepRunId, $idx, $total, $hash, $isFinal, $data, 0);
                    """;
                cmd.Parameters.AddWithValue("$runId", runId.ToString());
                cmd.Parameters.AddWithValue("$stepRunId", stepRunId.ToString());
                cmd.Parameters.AddWithValue("$idx", chunk.ChunkIndex);
                cmd.Parameters.AddWithValue("$total", chunk.TotalChunks);
                cmd.Parameters.AddWithValue("$hash", chunk.Sha256Checksum);
                cmd.Parameters.AddWithValue("$isFinal", chunk.IsFinal ? 1 : 0);
                cmd.Parameters.AddWithValue("$data", chunk.Data);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<PendingLogChunkRow>> GetPendingLogChunksAsync(int limit = 50, CancellationToken ct = default)
    {
        var results = new List<PendingLogChunkRow>();
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, run_id, step_run_id, chunk_index, total_chunks, sha256_checksum, is_final, chunk_data
            FROM pending_log_chunks
            WHERE uploaded = 0
            ORDER BY id ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new PendingLogChunkRow(
                reader.GetInt64(0),
                Guid.Parse(reader.GetString(1)),
                Guid.Parse(reader.GetString(2)),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetString(5),
                reader.GetInt32(6) == 1,
                (byte[])reader[7]));
        }

        return results;
    }

    public async Task MarkLogChunkUploadedAsync(long id, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE pending_log_chunks SET uploaded = 1 WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }

    public void Dispose() => _writeLock.Dispose();
}
