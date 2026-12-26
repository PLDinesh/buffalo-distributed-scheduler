using System.IO.Compression;
using System.Security.Cryptography;

namespace Scheduler.Shared.Logging;

public sealed record LogChunkData(
    int ChunkIndex,
    int TotalChunks,
    string Sha256Checksum,
    bool IsFinal,
    byte[] Data);

public static class LogChunker
{
    public const int MaxChunkBytes = 10 * 1024 * 1024; // 10 MB exact

    public static IReadOnlyList<LogChunkData> CompressAndChunk(byte[] rawBytes, int maxChunkBytes = MaxChunkBytes)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        using var input = new MemoryStream(rawBytes, writable: false);
        return CompressAndChunk(input, maxChunkBytes);
    }

    public static IReadOnlyList<LogChunkData> CompressAndChunk(Stream rawStream, int maxChunkBytes = MaxChunkBytes)
    {
        ArgumentNullException.ThrowIfNull(rawStream);
        if (maxChunkBytes <= 0 || maxChunkBytes > MaxChunkBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkBytes), $"Chunk size must be between 1 and {MaxChunkBytes} bytes.");
        }

        using var compressedStream = new MemoryStream();
        using (var gzip = new GZipStream(compressedStream, CompressionLevel.Fastest, leaveOpen: true))
        {
            rawStream.CopyTo(gzip);
        }

        var compressedBytes = compressedStream.ToArray();
        if (compressedBytes.Length == 0)
        {
            var emptyHash = ComputeSha256Hex([]);
            return [new LogChunkData(0, 1, emptyHash, true, [])];
        }

        var totalChunks = (int)Math.Ceiling(compressedBytes.Length / (double)maxChunkBytes);
        var chunks = new List<LogChunkData>(totalChunks);

        for (var i = 0; i < totalChunks; i++)
        {
            var offset = i * maxChunkBytes;
            var length = Math.Min(maxChunkBytes, compressedBytes.Length - offset);
            var slice = new byte[length];
            Buffer.BlockCopy(compressedBytes, offset, slice, 0, length);

            chunks.Add(new LogChunkData(
                ChunkIndex: i,
                TotalChunks: totalChunks,
                Sha256Checksum: ComputeSha256Hex(slice),
                IsFinal: i == totalChunks - 1,
                Data: slice));
        }

        return chunks;
    }

    public static byte[] ReassembleAndDecompress(IEnumerable<LogChunkData> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        var ordered = chunks.OrderBy(c => c.ChunkIndex).ToList();
        if (ordered.Count == 0)
        {
            return [];
        }

        var expectedTotal = ordered[0].TotalChunks;
        if (ordered.Count != expectedTotal)
        {
            throw new InvalidDataException($"Expected {expectedTotal} log chunks, but received {ordered.Count}.");
        }

        using var compressed = new MemoryStream();
        for (var i = 0; i < ordered.Count; i++)
        {
            var chunk = ordered[i];
            if (chunk.ChunkIndex != i)
            {
                throw new InvalidDataException($"Missing or out-of-sequence log chunk at index {i} (found {chunk.ChunkIndex}).");
            }

            var actualHash = ComputeSha256Hex(chunk.Data);
            if (!string.Equals(actualHash, chunk.Sha256Checksum, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA-256 checksum mismatch for chunk {i}. Expected {chunk.Sha256Checksum}, got {actualHash}.");
            }

            compressed.Write(chunk.Data, 0, chunk.Data.Length);
        }

        compressed.Position = 0;
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    public static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));
}
