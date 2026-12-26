using Scheduler.Shared.Logging;
using Xunit;

namespace Scheduler.Agent.Tests;

public sealed class LogChunkerTests
{
    [Fact]
    public void CompressAndChunk_Over25MbCompressed_SplitsInto3PlusChunksAndReassemblesIdentically()
    {
        // Use deterministic pseudo-random bytes so gzip output exceeds 25 MB
        var raw = new byte[26 * 1024 * 1024];
        new Random(42).NextBytes(raw);

        var chunks = LogChunker.CompressAndChunk(raw);

        Assert.True(chunks.Count >= 3, $"Expected >= 3 chunks, got {chunks.Count}.");
        Assert.All(chunks, c => Assert.True(c.Data.Length <= LogChunker.MaxChunkBytes));
        Assert.True(chunks[^1].IsFinal);
        Assert.All(chunks.Take(chunks.Count - 1), c => Assert.False(c.IsFinal));

        // Shuffle chunks (simulating out-of-order upload) and reassemble
        var shuffled = chunks.Reverse().ToList();
        var reassembled = LogChunker.ReassembleAndDecompress(shuffled);

        Assert.Equal(raw.Length, reassembled.Length);
        Assert.True(raw.AsSpan().SequenceEqual(reassembled));
    }

    [Fact]
    public void ReassembleAndDecompress_CorruptedChecksum_ThrowsInvalidDataException()
    {
        var raw = "sample log payload"u8.ToArray();
        var chunks = LogChunker.CompressAndChunk(raw);
        var corrupted = chunks[0] with { Sha256Checksum = new string('0', 64) };

        Assert.Throws<InvalidDataException>(() => LogChunker.ReassembleAndDecompress([corrupted]));
    }
}
