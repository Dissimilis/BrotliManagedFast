using System.Buffers;
using System.IO.Compression;
using SysBrotli = System.IO.Compression;

namespace BrotliManagedFast.Tests;

/// <summary>State kept between calls: idle decoder and encoder tables, and buffers that grow with the input.</summary>
public class ReuseAndPartsTests
{
    private static byte[] Native(byte[] compressed, int length)
    {
        var output = new byte[length + 1];
        Assert.True(SysBrotli.BrotliDecoder.TryDecompress(compressed, output, out int written));
        return output.AsSpan(0, written).ToArray();
    }

    // ------------------------------------------------------------------ encoder

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public void DirtyPooledTablesAreNeverRead(int quality)
    {
        // Binary data, so that the buckets have tags, and enough of it past a small window for the buffer to slide.
        byte[] data = Corpus.Ints(600_000, 51);
        var options = new BrotliCompressionOptions { Quality = quality, WindowLog = 16 };
        byte[]? expected = null;
        foreach (int poison in new[] { int.MinValue, int.MaxValue, -1, 0, 70_000 })
        {
            for (int bits = 16; bits <= 23; bits++)
            {
                int[] positions = ArrayPool<int>.Shared.Rent(1 << bits);
                positions.AsSpan().Fill(poison);
                ArrayPool<int>.Shared.Return(positions);
                byte[] tags = ArrayPool<byte>.Shared.Rent((1 << bits) + 64);
                new Random(bits).NextBytes(tags);
                ArrayPool<byte>.Shared.Return(tags);
            }
            using var stream = new MemoryStream();
            using (var brotli = new BrotliStream(stream, options, leaveOpen: true)) brotli.Write(data, 0, data.Length);
            byte[] compressed = stream.ToArray();
            Assert.True(data.AsSpan().SequenceEqual(Native(compressed, data.Length)));
            Assert.Equal(expected ??= compressed, compressed);
        }
    }
}
