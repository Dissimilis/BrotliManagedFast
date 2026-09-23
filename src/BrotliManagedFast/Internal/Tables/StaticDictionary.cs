using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BrotliManagedFast.Internal;

internal static partial class StaticDictionary
{
    public const int DataLength = 122784;

    /// <summary>Log2 of the number of words for each word length 0..31 (0 = no words of that length).</summary>
    public static ReadOnlySpan<byte> SizeBitsByLength => new byte[]
    {
        0, 0, 0, 0, 10, 10, 11, 11, 10, 10, 10, 10, 10, 9, 9, 8,
        7, 7, 8, 7, 7, 6, 6, 5, 5, 0, 0, 0, 0, 0, 0, 0,
    };

    /// <summary>Byte offset of the first word of each length 0..31.</summary>
    public static ReadOnlySpan<int> OffsetsByLength => new int[]
    {
        0, 0, 0, 0, 0, 4096, 9216, 21504, 35840, 44032, 53248, 63488, 74752, 87040, 93696, 100864,
        104704, 106752, 108928, 113536, 115968, 118528, 119872, 121280, 122016, 122784, 122784, 122784,
        122784, 122784, 122784, 122784,
    };
}

internal static partial class Transforms
{
    public const int Identity = 0;
    public const int OmitLast1 = 1;
    public const int OmitLast9 = 9;
    public const int UppercaseFirst = 10;
    public const int UppercaseAll = 11;
    public const int OmitFirst1 = 12;
    public const int OmitFirst9 = 20;

    /// <summary>Transform index whose result is the identity (no prefix/suffix); reference cutOffTransforms[0].</summary>
    public const int IdentityCutOff = 0;

    private static int ToUpperCase(Span<byte> p)
    {
        if (p[0] < 0xC0)
        {
            if (p[0] >= (byte)'a' && p[0] <= (byte)'z') p[0] ^= 32;
            return 1;
        }
        if (p[0] < 0xE0)
        {
            p[1] ^= 32;
            return 2;
        }
        p[2] ^= 5;
        return 3;
    }

    /// <summary>
    /// Applies transform <paramref name="transformIdx"/> to the dictionary word <paramref name="word"/>
    /// writing the result to <paramref name="dst"/>. Returns the number of bytes written.
    /// <paramref name="dst"/> must have room for at least len + 13 bytes (max prefix + suffix).
    /// </summary>
    public static int TransformDictionaryWord(Span<byte> dst, ReadOnlySpan<byte> word, int len, int transformIdx)
    {
        // Prefixes and suffixes are at most eight bytes: with sixteen bytes of room past the word each is one
        // eight-byte store (the bytes past its length are overwritten next or lie beyond the result).
        if (dst.Length >= len + 16) return TransformFast(dst, word, len, transformIdx);
        ReadOnlySpan<byte> data = Data;
        ReadOnlySpan<byte> ps = PrefixSuffix;
        ReadOnlySpan<ushort> map = PrefixSuffixMap;
        int prefixIdx = map[data[transformIdx * 3]];
        int type = data[transformIdx * 3 + 1];
        int suffixIdx = map[data[transformIdx * 3 + 2]];

        int idx = 0;
        int prefixLen = ps[prefixIdx++];
        while (prefixLen-- > 0) dst[idx++] = ps[prefixIdx++];

        int i = 0;
        int wordStart = 0;
        if (type <= OmitLast9)
        {
            len -= type;
        }
        else if (type >= OmitFirst1 && type <= OmitFirst9)
        {
            int skip = type - (OmitFirst1 - 1);
            wordStart += skip;
            len -= skip;
        }
        while (i < len) dst[idx++] = word[wordStart + i++];
        Uppercase(dst, idx, len, type);

        int suffixLen = ps[suffixIdx++];
        while (suffixLen-- > 0) dst[idx++] = ps[suffixIdx++];
        return idx;
    }

    private static int TransformFast(Span<byte> dst, ReadOnlySpan<byte> word, int len, int transformIdx)
    {
        byte[] affixes = Affixes;
        int t = transformIdx << 4;
        ref byte d = ref MemoryMarshal.GetReference(dst);
        int prefixLen = AffixLengths[transformIdx * 2];
        int suffixLen = AffixLengths[transformIdx * 2 + 1];
        int type = Data[transformIdx * 3 + 1];
        Unsafe.WriteUnaligned(ref d, Unsafe.ReadUnaligned<ulong>(ref affixes[t]));
        int wordStart = 0;
        if (type <= OmitLast9)
        {
            len -= type;
        }
        else if (type >= OmitFirst1 && type <= OmitFirst9)
        {
            wordStart = type - (OmitFirst1 - 1);
            len -= wordStart;
        }
        int idx = prefixLen;
        if (len > 0)
        {
            CopyShort(ref Unsafe.Add(ref d, idx), ref Unsafe.Add(ref MemoryMarshal.GetReference(word), wordStart), len);
            idx += len;
            Uppercase(dst, idx, len, type);
        }
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, idx), Unsafe.ReadUnaligned<ulong>(ref affixes[t + 8]));
        return idx + suffixLen;
    }

    /// <summary>Copies a dictionary word unchanged to the start of <paramref name="dst"/>.</summary>
    public static void CopyWord(Span<byte> dst, ReadOnlySpan<byte> word)
    {
        if (dst.Length >= word.Length + 16) CopyShort(ref MemoryMarshal.GetReference(dst), ref MemoryMarshal.GetReference(word), word.Length);
        else word.CopyTo(dst);
    }

    /// <summary>Copies 1 to 24 bytes as two overlapping unaligned moves (bytes one at a time below four).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CopyShort(ref byte dst, ref byte src, int len)
    {
        if (len >= 16)
        {
            Unsafe.CopyBlockUnaligned(ref dst, ref src, 16);
            Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dst, len - 16), ref Unsafe.Add(ref src, len - 16), 16);
        }
        else if (len >= 8)
        {
            Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<ulong>(ref src));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, len - 8), Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, len - 8)));
        }
        else if (len >= 4)
        {
            Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<uint>(ref src));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, len - 4), Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, len - 4)));
        }
        else
        {
            for (int i = 0; i < len; i++) Unsafe.Add(ref dst, i) = Unsafe.Add(ref src, i);
        }
    }

    private static void Uppercase(Span<byte> dst, int end, int len, int type)
    {
        if (type == UppercaseFirst)
        {
            if (len > 0) ToUpperCase(dst.Slice(end - len));
        }
        else if (type == UppercaseAll)
        {
            int p = end - len;
            int remaining = len;
            while (remaining > 0)
            {
                int step = ToUpperCase(dst.Slice(p));
                p += step;
                remaining -= step;
            }
        }
    }

    /// <summary>Sixteen bytes per transform: its prefix in the first eight, its suffix in the second (none is longer).</summary>
    private static readonly byte[] Affixes = BuildAffixes(out AffixLengths);

    /// <summary>Two bytes per transform: the lengths of its prefix and its suffix.</summary>
    private static readonly byte[] AffixLengths;

    private static byte[] BuildAffixes(out byte[] lengths)
    {
        ReadOnlySpan<byte> data = Data;
        ReadOnlySpan<byte> ps = PrefixSuffix;
        ReadOnlySpan<ushort> map = PrefixSuffixMap;
        var a = new byte[Count * 16];
        lengths = new byte[Count * 2];
        for (int t = 0; t < Count; t++)
        {
            int p = map[data[t * 3]];
            int s = map[data[t * 3 + 2]];
            ps.Slice(p + 1, ps[p]).CopyTo(a.AsSpan(t * 16, 8));
            ps.Slice(s + 1, ps[s]).CopyTo(a.AsSpan(t * 16 + 8, 8));
            lengths[t * 2] = ps[p];
            lengths[t * 2 + 1] = ps[s];
        }
        return a;
    }
}
