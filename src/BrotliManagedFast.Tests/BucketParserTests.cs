using System.Text;

namespace BrotliManagedFast.Tests;

/// <summary>
/// Qualities 5 to 9 take static-dictionary words, whose distances start beyond the window and beyond any prefix
/// dictionary, and cached-distance copies of two and three bytes.
/// </summary>
public class BucketParserTests
{
    /// <summary>Prose made of words that are in the static dictionary.</summary>
    private static byte[] Prose(int length, int seed)
    {
        string[] words =
        {
            "the", "of", "and", "which", "government", "information", "international", "between", "together",
            "however", "because", "available", "something", "different", "understand", "especially", "beautiful",
            "otherwise", "yesterday", "knowledge", "community", "development", "experience", "particular",
        };
        var rng = new Random(seed);
        var sb = new StringBuilder(length + 32);
        while (sb.Length < length)
        {
            string w = words[rng.Next(words.Length)];
            if (rng.Next(7) == 0) w = char.ToUpperInvariant(w[0]) + w.Substring(1);
            sb.Append(w).Append(rng.Next(9) == 0 ? ". " : " ");
        }
        return Encoding.ASCII.GetBytes(sb.ToString(0, length));
    }

    [Theory]
    [InlineData(5, 16)]
    [InlineData(6, 22)]
    [InlineData(7, 18)]
    [InlineData(8, 22)]
    [InlineData(9, 17)]
    public void DictionaryWordsRoundTripWithAPrefixDictionaryAcrossWindowSlides(int quality, int window)
    {
        // Longer than the window, so the buffer slides and the dictionary distance base moves with it.
        byte[] data = Prose(700_000, quality);
        byte[] prefix = Prose(20_000, 99);
        var options = new BrotliCompressionOptions { Quality = quality, WindowLog = window, Dictionary = BrotliDictionary.Create(prefix) };
        byte[] compressed = BrotliEncoder.Compress(data, options);
        byte[] decoded = BrotliDecoder.Decompress(compressed, new BrotliDecompressionOptions { Dictionary = BrotliDictionary.Create(prefix) });
        Assert.True(data.AsSpan().SequenceEqual(decoded));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(8)]
    public void DictionaryDistancesStartBeyondAPrefixDictionary(int quality)
    {
        // Random prefix bytes offer no matches, so every copy in short prose is a static-dictionary word, and each
        // of its distances must count the prefix dictionary as well as the window.
        byte[] prefix = new byte[5000];
        new Random(7).NextBytes(prefix);
        byte[] data = Prose(300, 11);
        var options = new BrotliCompressionOptions { Quality = quality, Dictionary = BrotliDictionary.Create(prefix) };
        byte[] compressed = BrotliEncoder.Compress(data, options);
        byte[] decoded = BrotliDecoder.Decompress(compressed, new BrotliDecompressionOptions { Dictionary = BrotliDictionary.Create(prefix) });
        Assert.True(data.AsSpan().SequenceEqual(decoded));
        byte[] withoutWords = BrotliEncoder.Compress(data, new BrotliCompressionOptions { Quality = 4, Dictionary = BrotliDictionary.Create(prefix) });
        Assert.True(compressed.Length < withoutWords.Length, $"q{quality} {compressed.Length} against q4 {withoutWords.Length}: no dictionary words were used");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(9)]
    public void DictionaryWordsDecodeUnderTheNativeDecoder(int quality)
    {
        // Short enough that the static dictionary is consulted early, before any repeat exists in the window.
        foreach (int n in new[] { 60, 400, 5000, 300_000 })
        {
            byte[] data = Prose(n, n);
            byte[] compressed = BrotliEncoder.Compress(data, new BrotliCompressionOptions { Quality = quality });
            Assert.True(data.AsSpan().SequenceEqual(EncoderRoundtripTests.NativeDecompress(compressed, n)), $"n={n}");
            Assert.True(data.AsSpan().SequenceEqual(BrotliDecoder.Decompress(compressed)), $"n={n}");
        }
    }

    [Fact]
    public void StreamedWithFlushesAtEveryBucketQuality()
    {
        byte[] data = Prose(400_000, 3);
        for (int quality = 5; quality <= 9; quality++)
        {
            using var enc = new BrotliEncoder(new BrotliCompressionOptions { Quality = quality, WindowLog = 16 });
            var output = new MemoryStream();
            var dst = new byte[1000];
            var rng = new Random(quality);
            int pos = 0;
            while (pos < data.Length)
            {
                int take = Math.Min(rng.Next(1, 40_000), data.Length - pos);
                bool final = pos + take == data.Length;
                var src = data.AsSpan(pos, take);
                for (;;)
                {
                    var st = enc.Compress(src, dst, out int consumed, out int written, final);
                    output.Write(dst, 0, written);
                    src = src.Slice(consumed);
                    if (st == System.Buffers.OperationStatus.Done) break;
                    if (st == System.Buffers.OperationStatus.NeedMoreData) break;
                }
                pos += take;
                if (!final && rng.Next(3) == 0)
                {
                    System.Buffers.OperationStatus fs;
                    do
                    {
                        fs = enc.Flush(dst, out int w);
                        output.Write(dst, 0, w);
                    } while (fs == System.Buffers.OperationStatus.DestinationTooSmall);
                }
            }
            byte[] compressed = output.ToArray();
            Assert.True(data.AsSpan().SequenceEqual(EncoderRoundtripTests.NativeDecompress(compressed, data.Length)), $"q{quality}");
        }
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    [Theory]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(9)]
    public void PrefixDictionaryIsFoundWithEitherKeyLength(int quality)
    {
        // Text makes the hasher key on five bytes and binary data on four, and the prefix dictionary is indexed
        // with whichever the first metablock chose: an input that repeats the dictionary must come out tiny.
        foreach (byte[] prefix in new[] { Prose(20_000, 5), RandomBytes(20_000, 5) })
        {
            var options = new BrotliCompressionOptions { Quality = quality, Dictionary = BrotliDictionary.Create(prefix) };
            byte[] compressed = BrotliEncoder.Compress(prefix, options);
            Assert.True(compressed.Length < 200, $"{compressed.Length} bytes");
            byte[] decoded = BrotliDecoder.Decompress(compressed, new BrotliDecompressionOptions { Dictionary = BrotliDictionary.Create(prefix) });
            Assert.True(prefix.AsSpan().SequenceEqual(decoded));
        }
    }

    [Fact]
    public void ShortTextRoundTrips()
    {
        // A five-byte key leaves the last four bytes of a block unkeyed.
        for (int quality = 5; quality <= 9; quality++)
        {
            for (int n = 1; n <= 40; n++)
            {
                byte[] data = Prose(n, n);
                byte[] compressed = BrotliEncoder.Compress(data, new BrotliCompressionOptions { Quality = quality });
                Assert.True(data.AsSpan().SequenceEqual(EncoderRoundtripTests.NativeDecompress(compressed, n)), $"q{quality} n={n}");
            }
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(8)]
    public void KeyLengthStaysWhenTheDataChangesKind(int quality)
    {
        // The key length is chosen once, from the first metablock; what follows may be the other kind of data.
        byte[] text = Prose(200_000, 8);
        byte[] binary = RandomBytes(150_000, 8);
        foreach (byte[] data in new[] { text.Concat(binary).Concat(text).ToArray(), binary.Concat(text).Concat(binary).ToArray() })
        {
            byte[] compressed = BrotliEncoder.Compress(data, new BrotliCompressionOptions { Quality = quality, WindowLog = 18 });
            Assert.True(data.AsSpan().SequenceEqual(EncoderRoundtripTests.NativeDecompress(compressed, data.Length)));
        }
    }
}
