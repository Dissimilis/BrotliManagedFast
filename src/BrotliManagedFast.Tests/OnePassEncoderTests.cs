using System.Buffers;

namespace BrotliManagedFast.Tests;

/// <summary>
/// Quality 0 emits while it parses, with its own metablock framing: merged metablocks, a switch to uncompressed
/// storage in the middle of a block, and a hash table that survives from one block to the next.
/// </summary>
public class OnePassEncoderTests
{
    private static byte[] Mixed(int length, int seed)
    {
        var rng = new Random(seed);
        var output = new MemoryStream(length + 4096);
        byte[] text = Corpus.Text(200_000, seed);
        while (output.Length < length)
        {
            switch (rng.Next(5))
            {
                case 0: output.Write(Corpus.Random(rng.Next(1, 150_000), rng.Next())); break;
                case 1: output.Write(text, 0, rng.Next(1, text.Length)); break;
                case 2: output.Write(new byte[rng.Next(1, 40_000)]); break;
                case 3:
                    // A repeat of something already written, possibly from far back.
                    byte[] so = output.ToArray();
                    int from = rng.Next(so.Length);
                    output.Write(so, from, Math.Min(so.Length - from, rng.Next(1, 100_000)));
                    break;
                default: output.Write(Corpus.Ints(rng.Next(1, 60_000), rng.Next())); break;
            }
        }
        return output.ToArray().AsSpan(0, length).ToArray();
    }

    [Theory]
    [InlineData(16)]
    [InlineData(18)]
    [InlineData(22)]
    public void InputsLargerThanTheWindowRoundTrip(int window)
    {
        byte[] data = Mixed(3_500_000, window);
        byte[] compressed = BrotliEncoder.Compress(data, new BrotliCompressionOptions { Quality = 0, WindowLog = window });
        Assert.True(data.AsSpan().SequenceEqual(EncoderRoundtripTests.NativeDecompress(compressed, data.Length)));
        Assert.True(data.AsSpan().SequenceEqual(BrotliDecoder.Decompress(compressed)));
    }

    [Fact]
    public void IncompressibleRunFollowedByMatchesSwitchesToUncompressedStorage()
    {
        // 200 KB of noise, then a copy of part of it: the first match comes after an insert far longer than the
        // metablock's compressed progress, which is where the one-pass encoder stores the run uncompressed.
        byte[] noise = Corpus.Random(200_000, 3);
        byte[] data = noise.Concat(noise.AsSpan(1000, 50_000).ToArray()).Concat(Corpus.Text(100_000, 4)).ToArray();
        byte[] compressed = BrotliEncoder.Compress(data, new BrotliCompressionOptions { Quality = 0 });
        Assert.True(compressed.Length <= BrotliEncoder.GetMaxCompressedLength(data.Length));
        Assert.True(compressed.Length < data.Length - 40_000, $"{compressed.Length}");
        Assert.True(data.AsSpan().SequenceEqual(EncoderRoundtripTests.NativeDecompress(compressed, data.Length)));
        Assert.True(data.AsSpan().SequenceEqual(BrotliDecoder.Decompress(compressed)));
    }

    [Fact]
    public void StreamingWithFlushesAcrossManyBlocks()
    {
        byte[] data = Mixed(2_500_000, 9);
        using var enc = new BrotliEncoder(new BrotliCompressionOptions { Quality = 0, WindowLog = 17 });
        var output = new MemoryStream();
        var dst = new byte[4096];
        int pos = 0;
        var rng = new Random(9);
        while (pos < data.Length)
        {
            int take = Math.Min(rng.Next(1, 200_000), data.Length - pos);
            bool final = pos + take == data.Length;
            var src = data.AsSpan(pos, take);
            for (;;)
            {
                var st = enc.Compress(src, dst, out int consumed, out int written, final);
                output.Write(dst, 0, written);
                src = src.Slice(consumed);
                if (st == OperationStatus.Done) break;
                if (st == OperationStatus.NeedMoreData) { Assert.True(src.IsEmpty); break; }
                Assert.Equal(OperationStatus.DestinationTooSmall, st);
            }
            pos += take;
            if (rng.Next(3) == 0 && pos < data.Length)
            {
                OperationStatus fs;
                do
                {
                    fs = enc.Flush(dst, out int w);
                    output.Write(dst, 0, w);
                } while (fs == OperationStatus.DestinationTooSmall);
                Assert.Equal(OperationStatus.Done, fs);
            }
        }
        byte[] compressed = output.ToArray();
        Assert.True(data.AsSpan().SequenceEqual(EncoderRoundtripTests.NativeDecompress(compressed, data.Length)));
        Assert.True(data.AsSpan().SequenceEqual(BrotliDecoder.Decompress(compressed)));
    }

    [Fact]
    public void EveryShortLengthRoundTrips()
    {
        byte[] text = Corpus.Text(4096, 1);
        for (int n = 0; n <= 600; n++)
        {
            byte[] data = text.AsSpan(0, n).ToArray();
            byte[] compressed = BrotliEncoder.Compress(data, new BrotliCompressionOptions { Quality = 0 });
            Assert.True(data.AsSpan().SequenceEqual(EncoderRoundtripTests.NativeDecompress(compressed, n)), $"n={n}");
        }
    }
}
