using System.Buffers;
using System.IO.Compression;
using SysBrotli = System.IO.Compression;

namespace BrotliManagedFast.Tests;

/// <summary>
/// State kept between calls (idle decoder and encoder tables), buffers that grow with the input, and streams whose
/// parts are compressed on separate threads with the input before them as history.
/// </summary>
public class ReuseAndPartsTests
{
    private static byte[] Native(byte[] compressed, int length)
    {
        var output = new byte[length + 1];
        Assert.True(SysBrotli.BrotliDecoder.TryDecompress(compressed, output, out int written));
        return output.AsSpan(0, written).ToArray();
    }

    private static byte[] NativeCompress(byte[] data, int quality)
    {
        var output = new byte[data.Length + 1024];
        Assert.True(SysBrotli.BrotliEncoder.TryCompress(data, output, out int written, quality, 22));
        return output.AsSpan(0, written).ToArray();
    }

    /// <summary>Text, integers and incompressible bytes in turn, repeating from half way.</summary>
    private static byte[] Mixed(int length)
    {
        var data = new byte[length];
        int half = length / 2;
        for (int at = 0, k = 0; at < half; k++)
        {
            byte[] piece = (k % 3) switch { 0 => Corpus.Text(60_000, k), 1 => Corpus.Ints(45_000, k), _ => Corpus.Random(20_000, k) };
            int n = Math.Min(piece.Length, half - at);
            piece.AsSpan(0, n).CopyTo(data.AsSpan(at));
            at += n;
        }
        data.AsSpan(0, length - half).CopyTo(data.AsSpan(half));
        return data;
    }

    // ------------------------------------------------------------------ decoder

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(11)]
    public void EveryTruncationOfASmallStreamIsRejected(int quality)
    {
        foreach (byte[] data in new[] { Corpus.Text(700, 5), Corpus.Ints(400, 6), Corpus.Random(90, 7) })
        {
            byte[] compressed = NativeCompress(data, quality);
            var output = new byte[data.Length + 32];
            for (int n = 0; n < compressed.Length; n++)
            {
                // The bytes after the cut are there in memory: the decoder must not have looked at them.
                Assert.False(BrotliDecoder.TryDecompress(compressed.AsSpan(0, n), output, out _), $"quality {quality}, {n} of {compressed.Length} bytes");
                Assert.True(BrotliDecoder.TryDecompress(compressed, output, out int written));
                Assert.True(data.AsSpan().SequenceEqual(output.AsSpan(0, written)));
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(30)]
    [InlineData(63)]
    [InlineData(1000)]
    public void InputInPiecesDecodesTheSame(int piece)
    {
        byte[] data = Mixed(90_000);
        foreach (int quality in new[] { 1, 5, 11 })
        {
            byte[] compressed = NativeCompress(data, quality);
            var output = new byte[data.Length];
            using var decoder = new BrotliDecoder(null);
            int written = 0;
            int consumed = 0;
            OperationStatus status = OperationStatus.NeedMoreData;
            while (status == OperationStatus.NeedMoreData)
            {
                int n = Math.Min(piece, compressed.Length - consumed);
                status = decoder.Decompress(compressed.AsSpan(consumed, n), output.AsSpan(written), out int c, out int w);
                consumed += c;
                written += w;
                Assert.True(c + w > 0 || status == OperationStatus.Done);
            }
            Assert.Equal(OperationStatus.Done, status);
            Assert.Equal(data.Length, written);
            Assert.True(data.AsSpan().SequenceEqual(output));
        }
    }

    [Fact]
    public void ADecoderKeptAfterAFailureOrOtherOptionsStartsClean()
    {
        byte[] text = Corpus.Text(20_000, 31);
        byte[] dictionaryBytes = Corpus.Text(4_000, 32);
        byte[] plain = NativeCompress(text, 9);
        byte[] quoting = dictionaryBytes.AsSpan(500, 3000).ToArray();
        BrotliDictionary dictionary = BrotliDictionary.Create(dictionaryBytes);
        byte[] withDictionary = BrotliEncoder.Compress(quoting, new BrotliCompressionOptions { Quality = 5, Dictionary = dictionary });
        byte[] corrupt = plain.ToArray();
        for (int i = 40; i < 80; i++) corrupt[i] ^= 0x5A;
        var small = new byte[100];
        for (int round = 0; round < 3; round++)
        {
            Assert.True(text.AsSpan().SequenceEqual(BrotliDecoder.Decompress(plain)));
            Assert.False(BrotliDecoder.TryDecompress(plain, small, out _));
            Assert.True(quoting.AsSpan().SequenceEqual(BrotliDecoder.Decompress(withDictionary, new BrotliDecompressionOptions { Dictionary = dictionary })));
            // Without the dictionary the same stream must not find the one used just before.
            var output = new byte[quoting.Length];
            bool decoded = BrotliDecoder.TryDecompress(withDictionary, output, out int written);
            Assert.False(decoded && quoting.AsSpan().SequenceEqual(output.AsSpan(0, written)));
            Assert.ThrowsAny<Exception>(() => BrotliDecoder.Decompress(plain, new BrotliDecompressionOptions { MaxOutputLength = 1000 }));
            Assert.ThrowsAny<Exception>(() => BrotliDecoder.Decompress(plain.AsSpan(0, plain.Length / 2)));
            if (BrotliDecoder.TryDecompress(corrupt, new byte[text.Length], out _)) Assert.Fail("The corrupt stream decoded.");
            Assert.True(text.AsSpan().SequenceEqual(BrotliDecoder.Decompress(plain)));
        }
    }

    /// <summary>Decompresses something else whenever it is asked for memory, as a writer over another codec might.</summary>
    private sealed class NestingWriter(byte[] otherCompressed, byte[] other) : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> _inner = new();

        public ReadOnlySpan<byte> Written => _inner.WrittenSpan;

        public void Advance(int count) => _inner.Advance(count);

        public Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Assert.True(other.AsSpan().SequenceEqual(BrotliDecoder.Decompress(otherCompressed)));
            Assert.True(other.AsSpan().SequenceEqual(BrotliDecoder.Decompress(BrotliEncoder.Compress(other, new BrotliCompressionOptions { Quality = 1 }))));
            return _inner.GetSpan(sizeHint);
        }
    }

    [Fact]
    public void CallsInsideAnotherCallDoNotShareItsState()
    {
        byte[] data = Mixed(300_000);
        byte[] other = Corpus.Text(5_000, 41);
        byte[] otherCompressed = NativeCompress(other, 5);

        var decoded = new NestingWriter(otherCompressed, other);
        BrotliDecoder.Decompress(NativeCompress(data, 5), decoded);
        Assert.True(data.AsSpan().SequenceEqual(decoded.Written));

        foreach (int quality in new[] { 0, 1, 4, 5, 9 })
        {
            var encoded = new NestingWriter(otherCompressed, other);
            BrotliEncoder.Compress(data, encoded, new BrotliCompressionOptions { Quality = quality });
            Assert.True(data.AsSpan().SequenceEqual(Native(encoded.Written.ToArray(), data.Length)));
        }
    }

    // ------------------------------------------------------------------ encoder

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(9)]
    [InlineData(10)]
    public void AStreamOfUnknownSizeGrowsItsBuffer(int quality)
    {
        foreach (int length in new[] { 0, 1, 7, 65_535, 65_536, 65_537, 400_000 })
        {
            byte[] data = Mixed(length);
            foreach (int piece in new[] { 977, 70_000, int.MaxValue })
            {
                using var stream = new MemoryStream();
                using (var brotli = new BrotliStream(stream, new BrotliCompressionOptions { Quality = quality }, leaveOpen: true))
                {
                    for (int at = 0; at < length; at += Math.Min(piece, length - at)) brotli.Write(data, at, Math.Min(piece, length - at));
                }
                Assert.True(data.AsSpan().SequenceEqual(Native(stream.ToArray(), length)), $"quality {quality}, {length} bytes by {piece}");
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(9)]
    public void InputPastTheWindowSlidesTheBuffer(int quality)
    {
        byte[] data = Mixed(3_000_000);
        foreach (int windowLog in new[] { 10, 16, 18 })
        {
            using var stream = new MemoryStream();
            using (var brotli = new BrotliStream(stream, new BrotliCompressionOptions { Quality = quality, WindowLog = windowLog }, leaveOpen: true))
            {
                for (int at = 0; at < data.Length; at += 123_457) brotli.Write(data, at, Math.Min(123_457, data.Length - at));
            }
            Assert.True(data.AsSpan().SequenceEqual(Native(stream.ToArray(), data.Length)), $"window {windowLog}");
        }
    }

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

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(11)]
    public void FlushesOfAnySizeRoundtrip(int quality)
    {
        byte[] data = Mixed(300_000);
        using var stream = new MemoryStream();
        using (var brotli = new BrotliStream(stream, new BrotliCompressionOptions { Quality = quality }, leaveOpen: true))
        {
            brotli.Flush();
            int at = 0;
            foreach (int n in new[] { 1, 0, 3, 200, 90_000, 5, 150_000, 1000 })
            {
                brotli.Write(data, at, n);
                brotli.Flush();
                at += n;
            }
            brotli.Write(data, at, data.Length - at);
        }
        Assert.True(data.AsSpan().SequenceEqual(Native(stream.ToArray(), data.Length)));
    }

    [Fact]
    public void AnEncoderAfterAnAbandonedOneIsUnaffected()
    {
        byte[] data = Mixed(200_000);
        foreach (int quality in new[] { 0, 1, 4, 5, 9, 11 })
        {
            var options = new BrotliCompressionOptions { Quality = quality };
            byte[] expected = BrotliEncoder.Compress(data, options);
            using (var abandoned = new BrotliEncoder(options))
            {
                abandoned.Compress(Corpus.Random(150_000, 9), new byte[100], out _, out _, isFinalBlock: false);
                abandoned.Flush(new byte[100], out _);
            }
            Assert.False(BrotliEncoder.TryCompress(data, new byte[50], out _, options));
            Assert.Equal(expected, BrotliEncoder.Compress(data, options));
        }
    }

    // ------------------------------------------------------------------ parts of one stream

    [Theory]
    [MemberData(nameof(AllQualities))]
    public void PartsWithHistoryMakeOneStream(int quality)
    {
        byte[] data = Mixed(quality >= 10 ? 300_000 : 1_000_003);
        foreach (int windowLog in new[] { 10, 16, 22 })
        {
            foreach (int chunk in new[] { 65_536, 131_071, 262_144 })
            {
                var options = new BrotliCompressionOptions { Quality = quality, WindowLog = windowLog };
                byte[] compressed = BrotliParallel.Compress(data, options, chunk, 4);
                Assert.True(data.AsSpan().SequenceEqual(Native(compressed, data.Length)), $"window {windowLog}, chunks of {chunk}: native");
                Assert.True(data.AsSpan().SequenceEqual(BrotliDecoder.Decompress(compressed)), $"window {windowLog}, chunks of {chunk}");
                Assert.Equal(compressed, BrotliParallel.Compress(data, options, chunk, 2));
                Assert.Equal(quality, options.Quality);
                Assert.Equal(windowLog, options.WindowLog);
            }
        }
    }

    public static IEnumerable<object[]> AllQualities() => Enumerable.Range(0, 12).Select(q => new object[] { q });

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(11)]
    public void ATinyLastPartRoundtrips(int quality)
    {
        byte[] data = Mixed(65_536 * 2 + 10);
        for (int tail = 1; tail <= 10; tail++)
        {
            byte[] input = data.AsSpan(0, 65_536 * 2 + tail).ToArray();
            byte[] compressed = BrotliParallel.Compress(input, new BrotliCompressionOptions { Quality = quality }, 65_536, 3);
            Assert.True(input.AsSpan().SequenceEqual(Native(compressed, input.Length)), $"{tail} bytes");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(10)]
    public void PartsReferToTheInputBeforeThem(int quality)
    {
        // Every chunk repeats the same incompressible bytes, so only the first has to carry them.
        byte[] unique = Corpus.Random(65_536, 77);
        byte[] data = Enumerable.Repeat(unique, 6).SelectMany(x => x).ToArray();
        byte[] compressed = BrotliParallel.Compress(data, new BrotliCompressionOptions { Quality = quality }, 65_536, 4);
        Assert.True(data.AsSpan().SequenceEqual(Native(compressed, data.Length)));
        Assert.InRange(compressed.Length, 1, unique.Length + 2_000);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(11)]
    public void PartsWithALargeWindowRoundtrip(int quality)
    {
        byte[] data = Mixed(400_000);
        byte[] compressed = BrotliParallel.Compress(data, new BrotliCompressionOptions { Quality = quality, LargeWindow = true, WindowLog = 26 }, 65_536, 4);
        Assert.True(data.AsSpan().SequenceEqual(BrotliDecoder.Decompress(compressed, new BrotliDecompressionOptions { MaxWindowLog = 26 })));
    }
}
