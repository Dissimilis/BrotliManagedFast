using System;
using Xunit;

namespace BrotliManagedFast.Tests;

public class DictionaryBoundaryTests
{
    /// <summary>A match found in the dictionary must stop at the dictionary's end even when the stream continues it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(11)]
    public void DictionaryMatchStopsAtDictionaryEnd(int quality)
    {
        byte[] dictionary = new byte[64];
        for (int i = 0; i < dictionary.Length; i++) dictionary[i] = (byte)('a' + i % 26);
        // The input repeats the dictionary tail and then continues with the dictionary head, so a naive
        // match runs straight through the dictionary end into the stream.
        byte[] input = new byte[300];
        for (int i = 0; i < input.Length; i++) input[i] = dictionary[(dictionary.Length - 12 + i) % dictionary.Length];
        var options = new BrotliCompressionOptions { Quality = quality, WindowLog = 22, Dictionary = BrotliDictionary.Create(dictionary) };
        byte[] compressed = BrotliEncoder.Compress(input, options);
        byte[] decoded = BrotliDecoder.Decompress(compressed, new BrotliDecompressionOptions { Dictionary = BrotliDictionary.Create(dictionary) });
        Assert.Equal(input, decoded);
    }

    /// <summary>
    /// A small payload with a large prefix dictionary must still use a hash table wide enough for the
    /// dictionary's positions. Sizing the table from the payload alone compressed 200 bytes quoted
    /// verbatim from a 64 KB dictionary to 133 bytes instead of 17.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(9)]
    public void SmallPayloadStillMatchesALargeDictionary(int quality)
    {
        byte[] dictionary = new byte[64 * 1024];
        var rng = new Random(20260920);
        rng.NextBytes(dictionary);
        // The payload is a verbatim slice from deep inside the dictionary, so every byte of it is
        // reachable as one long match and a working encoder codes it in a handful of bytes.
        byte[] input = new byte[200];
        Array.Copy(dictionary, 40000, input, 0, input.Length);

        var options = new BrotliCompressionOptions
        {
            Quality = quality,
            SizeHint = input.Length,
            Dictionary = BrotliDictionary.Create(dictionary),
        };
        byte[] compressed = BrotliEncoder.Compress(input, options);
        byte[] decoded = BrotliDecoder.Decompress(
            compressed, new BrotliDecompressionOptions { Dictionary = BrotliDictionary.Create(dictionary) });

        Assert.Equal(input, decoded);
        // Random data has no internal redundancy, so anything near the payload size means the
        // dictionary was not consulted. The observed good value is 17 bytes.
        Assert.True(compressed.Length < 64, $"quality {quality} produced {compressed.Length} bytes; the dictionary match was lost");
    }

    [Fact]
    public void ConcatenableWithDictionaryIsRejected()
    {
        var options = new BrotliCompressionOptions { Concatenable = true, Dictionary = BrotliDictionary.Create(new byte[16]) };
        Assert.Throws<ArgumentException>(() => BrotliEncoder.Compress(new byte[100], options));
    }

    /// <summary>
    /// Quality 2 probes the last distance at every position. After a match into the prefix dictionary that distance
    /// can stay cached while the window slides the dictionary out, and then points before the buffer's start: the
    /// probe must skip it rather than read there.
    /// </summary>
    [Fact]
    public void CachedDictionaryDistanceOutlivesTheDictionary()
    {
        var rng = new Random(20260923);
        byte[] dictionary = new byte[16 * 1024];
        rng.NextBytes(dictionary);
        // Compressible text, then the dictionary's first 32 bytes (the block's last match, at the largest dictionary
        // distance), then random bytes: stored raw, those blocks keep the cache as the first block left it, until the
        // buffer slides that distance's target out.
        byte[] input = new byte[64000 + 32 + 400000];
        rng.NextBytes(input);
        byte[] text = System.Text.Encoding.ASCII.GetBytes("the quick brown fox jumps over the lazy dog ");
        for (int i = 0; i < 64000; i++) input[i] = text[i % text.Length];
        Array.Copy(dictionary, 0, input, 64000, 32);
        var options = new BrotliCompressionOptions { Quality = 2, WindowLog = 16, Dictionary = BrotliDictionary.Create(dictionary) };
        // Written in small pieces, so the buffer slides as far as the window allows before each block.
        using var encoder = new BrotliEncoder(options);
        var output = new System.IO.MemoryStream();
        var dst = new byte[1 << 16];
        for (int pos = 0; pos < input.Length; pos += 4096)
        {
            bool final = pos + 4096 >= input.Length;
            ReadOnlySpan<byte> src = input.AsSpan(pos, Math.Min(4096, input.Length - pos));
            for (;;)
            {
                var status = encoder.Compress(src, dst, out int consumed, out int written, final);
                output.Write(dst, 0, written);
                src = src.Slice(consumed);
                if (status == System.Buffers.OperationStatus.Done || status == System.Buffers.OperationStatus.NeedMoreData) break;
            }
        }
        byte[] decoded = BrotliDecoder.Decompress(output.ToArray(), new BrotliDecompressionOptions { Dictionary = BrotliDictionary.Create(dictionary) });
        Assert.Equal(input, decoded);
    }
}
