using BrotliManagedFast.Internal;

namespace BrotliManagedFast.Tests;

/// <summary>
/// The static-dictionary transforms have a fast path that stores prefixes and suffixes eight bytes at a time when
/// the destination has room, and a byte-wise one otherwise; both must produce the same bytes.
/// </summary>
public class TransformTests
{
    [Fact]
    public void FastAndBytewiseTransformsAgreeForEveryTransformAndLength()
    {
        for (int len = Constants.MinDictionaryWordLength; len <= Constants.MaxDictionaryWordLength; len++)
        {
            int bits = StaticDictionary.SizeBitsByLength[len];
            if (bits == 0) continue;
            foreach (int wordIdx in new[] { 0, (1 << bits) - 1 })
            {
                ReadOnlySpan<byte> word = StaticDictionary.Data.Slice(StaticDictionary.OffsetsByLength[len] + wordIdx * len, len);
                for (int t = 0; t < Transforms.Count; t++)
                {
                    // Room for the result only: the byte-wise path.
                    var tight = new byte[len + 13];
                    int tightLen = Transforms.TransformDictionaryWord(tight, word, len, t);
                    // Plenty of room, prefilled so stray stores past the result would not matter but a short one would.
                    var roomy = new byte[len + 64];
                    roomy.AsSpan().Fill(0xAA);
                    int roomyLen = Transforms.TransformDictionaryWord(roomy, word, len, t);
                    Assert.Equal(tightLen, roomyLen);
                    Assert.True(tight.AsSpan(0, tightLen).SequenceEqual(roomy.AsSpan(0, roomyLen)), $"transform {t}, length {len}, word {wordIdx}");
                }
            }
        }
    }
}
