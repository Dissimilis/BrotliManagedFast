using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if !NETSTANDARD2_0
using System.Numerics;
using System.Runtime.Intrinsics;
#endif

namespace BrotliManagedFast.Internal;

/// <summary>
/// Quality 0: one-pass compression in the manner of the reference's compress_fragment.c. A match is emitted to
/// the bit stream as soon as it is found, so there is no command buffer and no second pass. The literal code is
/// built before parsing from a sample of the block, the command code comes from the previous block's statistics
/// (a fixed default for the first), and commands use a compact 128-symbol alphabet that maps onto the full one.
/// Unlike the reference, the hash table persists across blocks, so matches may reach into earlier input.
/// </summary>
internal sealed partial class EncoderCore
{
    private const int OnePassMinMatch = 5;
    private const ulong OnePassHashMul = 0x1E35A7BDUL;   // reference kHashMul32
    private const int OnePassFirstBlockSize = 3 << 15;
    private const int OnePassMergeBlockSize = 1 << 16;
    private const int OnePassMaxMergedSize = 1 << 20;
    private const int OnePassMinRatio = 980;             // acceptable loss for the incompressible speed-up is 2%

    /// <summary>
    /// The one-pass state. A thread keeps one idle, since on a small payload allocating it was much of the encode;
    /// a reused one holds old data, and every entry is written before it is read.
    /// </summary>
    private sealed class OnePassState
    {
        /// <summary>
        /// The hot loop's tables in one array, so they cost one register: [0, 128) the compact command and distance
        /// code as (depth &lt;&lt; 16) | bits (symbols 0..63 commands, 64..127 distances), [128, 256) the command
        /// histogram, [256, 512) the literal code.
        /// </summary>
        public readonly uint[] Codes = new uint[512];
        public readonly byte[] CmdDepth = new byte[128];
        /// <summary>The stored form of the command and distance trees, written verbatim at the start of the next block.</summary>
        public byte[] StoredCmdCode = new byte[512];
        public int StoredCmdCodeBits;
        public readonly uint[] Histogram = new uint[256];
        public readonly byte[] TmpDepth = new byte[Constants.NumCommandSymbols];
        public readonly uint[] TmpCodes = new uint[64];
        public readonly byte[] Depth64 = new byte[64];

        private static readonly uint[] DefaultCodes = BuildDefaultCodes();

        [ThreadStatic]
        private static OnePassState? t_idle;

        public static OnePassState Rent()
        {
            OnePassState s = t_idle ?? new OnePassState();
            t_idle = null;
            DefaultCodes.CopyTo(s.Codes, 0);
            DefaultCommandCode.CopyTo(s.StoredCmdCode);
            s.StoredCmdCodeBits = DefaultCommandCodeNumBits;
            return s;
        }

        public static void Return(OnePassState s) => t_idle = s;

        private static uint[] BuildDefaultCodes()
        {
            var codes = new uint[128];
            ReadOnlySpan<byte> depths = DefaultCommandDepths;
            for (int i = 0; i < depths.Length; i++) codes[i] = depths[i] == 0 ? 0 : ((uint)depths[i] << 16) | DefaultCommandBits[i];
            return codes;
        }
    }

    private OnePassState? _onePass;

    // Reference InitCommandPrefixCodes: the code used for the first block, and its stored form.
    private static ReadOnlySpan<byte> DefaultCommandDepths => new byte[]
    {
        0, 4, 4, 5, 6, 6, 7, 7, 7, 7, 7, 8, 8, 8, 8, 8,
        0, 0, 0, 4, 4, 4, 4, 4, 5, 5, 6, 6, 6, 6, 7, 7,
        7, 7, 10, 10, 10, 10, 10, 10, 0, 4, 4, 5, 5, 5, 6, 6,
        7, 8, 8, 9, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10,
        5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        6, 6, 6, 6, 6, 6, 5, 5, 5, 5, 5, 5, 4, 4, 4, 4,
        4, 4, 4, 5, 5, 5, 5, 5, 5, 6, 6, 7, 7, 7, 8, 10,
        12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12,
    };

    private static readonly ushort[] DefaultCommandBits =
    {
        0, 0, 8, 9, 3, 35, 7, 71,
        39, 103, 23, 47, 175, 111, 239, 31,
        0, 0, 0, 4, 12, 2, 10, 6,
        13, 29, 11, 43, 27, 59, 87, 55,
        15, 79, 319, 831, 191, 703, 447, 959,
        0, 14, 1, 25, 5, 21, 19, 51,
        119, 159, 95, 223, 479, 991, 63, 575,
        127, 639, 383, 895, 255, 767, 511, 1023,
        14, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        27, 59, 7, 39, 23, 55, 30, 1, 17, 9, 25, 5, 0, 8, 4, 12,
        2, 10, 6, 21, 13, 29, 3, 19, 11, 15, 47, 31, 95, 63, 127, 255,
        767, 2815, 1791, 3839, 511, 2559, 1535, 3583, 1023, 3071, 2047, 4095,
    };

    private static ReadOnlySpan<byte> DefaultCommandCode => new byte[]
    {
        0xff, 0x77, 0xd5, 0xbf, 0xe7, 0xde, 0xea, 0x9e, 0x51, 0x5d, 0xde, 0xc6,
        0x70, 0x57, 0xbc, 0x58, 0x58, 0x58, 0xd8, 0xd8, 0x58, 0xd5, 0xcb, 0x8c,
        0xea, 0xe0, 0xc3, 0x87, 0x1f, 0x83, 0xc1, 0x60, 0x1c, 0x67, 0xb2, 0xaa,
        0x06, 0x83, 0xc1, 0x60, 0x30, 0x18, 0xcc, 0xa1, 0xce, 0x88, 0x54, 0x94,
        0x46, 0xe1, 0xb0, 0xd0, 0x4e, 0xb2, 0xf7, 0x04, 0x00,
    };

    private const int DefaultCommandCodeNumBits = 448;

    /// <summary>Initial command histogram of every block (reference kCmdHistoSeed): keeps the usable symbols codable.</summary>
    private static ReadOnlySpan<byte> CmdHistoSeed => new byte[]
    {
        0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 0, 0, 0, 0,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int OnePassHash(ulong w, int shift) => (int)(((w << 24) * OnePassHashMul) >> shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int OnePassHashAt(ulong w, int offset, int shift) => (int)((((w >> (8 * offset)) << 24) * OnePassHashMul) >> shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool OnePassIsMatch(ref byte b, int p1, int p2) =>
        Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref b, (nuint)(uint)p1)) == Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref b, (nuint)(uint)p2))
        && Unsafe.Add(ref b, (nuint)(uint)(p1 + 4)) == Unsafe.Add(ref b, (nuint)(uint)(p2 + 4));

    /// <summary>As <see cref="Read64"/>, for an index known not to be negative (a free zero extension instead of a sign extension).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Read64U(ref byte b, int i)
    {
        ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref b, (nuint)(uint)i));
        return BitConverter.IsLittleEndian ? w : BinaryPrimitives.ReverseEndianness(w);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long PutCode(ref byte storage, long bitPos, uint code) =>
        BitWriter.Put(ref storage, bitPos, (int)(code >> 16), code & 0xFFFF);

    /// <summary>A code followed by <paramref name="nExtra"/> extra bits, in one write.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long PutCode(ref byte storage, long bitPos, uint code, int nExtra, uint extra)
    {
        int depth = (int)(code >> 16);
        return BitWriter.Put(ref storage, bitPos, depth + nExtra, ((ulong)extra << depth) | (code & 0xFFFF));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Log2Floor(uint v) => BitOperations.Log2(v);

    /// <summary>Requires <paramref name="insertLen"/> &lt; 6210.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EmitInsertLen(int insertLen, ref uint cmd, ref byte st, long bp)
    {
        if (insertLen < 6)
        {
            int code = insertLen + 40;
            Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)code));
        }
        if (insertLen < 130)
        {
            int tail = insertLen - 2;
            int nbits = Log2Floor((uint)tail) - 1;
            int prefix = tail >> nbits;
            int code = (nbits << 1) + prefix + 42;
            Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)code), nbits, (uint)(tail - (prefix << nbits)));
        }
        if (insertLen < 2114)
        {
            int tail = insertLen - 66;
            int nbits = Log2Floor((uint)tail);
            int code = nbits + 50;
            Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)code), nbits, (uint)(tail - (1 << nbits)));
        }
        Unsafe.Add(ref cmd, 128 + 61)++;
        return PutCode(ref st, bp, Unsafe.Add(ref cmd, 61), 12, (uint)(insertLen - 2114));
    }

    /// <summary>
    /// The command code for <paramref name="insertLen"/> (below 6210) with its extra bits, as one bit string of
    /// <paramref name="nBits"/> bits, at most 27; the same bits <see cref="EmitInsertLen"/> writes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong InsertLenBits(int insertLen, ref uint cmd, out int nBits)
    {
        int code, nExtra;
        uint extra;
        if (insertLen < 6)
        {
            code = insertLen + 40;
            nExtra = 0;
            extra = 0;
        }
        else if (insertLen < 130)
        {
            int tail = insertLen - 2;
            nExtra = Log2Floor((uint)tail) - 1;
            int prefix = tail >> nExtra;
            code = (nExtra << 1) + prefix + 42;
            extra = (uint)(tail - (prefix << nExtra));
        }
        else if (insertLen < 2114)
        {
            int tail = insertLen - 66;
            nExtra = Log2Floor((uint)tail);
            code = nExtra + 50;
            extra = (uint)(tail - (1 << nExtra));
        }
        else
        {
            code = 61;
            nExtra = 12;
            extra = (uint)(insertLen - 2114);
        }
        Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
        uint c = Unsafe.Add(ref cmd, (nuint)(uint)code);
        int depth = (int)(c >> 16);
        nBits = depth + nExtra;
        return ((ulong)extra << depth) | (c & 0xFFFF);
    }

    /// <summary>The distance code and extra bits <see cref="EmitDistance"/> writes, as one bit string.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong DistanceBits(int distance, ref uint cmd, out int nBits)
    {
        int d = distance + 3;
        int nbits = Log2Floor((uint)d) - 1;
        int prefix = (d >> nbits) & 1;
        int offset = (2 + prefix) << nbits;
        int distcode = 2 * (nbits - 1) + prefix + 80;
        Unsafe.Add(ref cmd, (nuint)(uint)(128 + distcode))++;
        uint c = Unsafe.Add(ref cmd, (nuint)(uint)distcode);
        int depth = (int)(c >> 16);
        nBits = depth + nbits;
        return ((ulong)(uint)(d - offset) << depth) | (c & 0xFFFF);
    }

    /// <summary>The copy-length code and extra bits <see cref="EmitCopyLen"/> writes for lengths below 134, as one bit string.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ShortCopyLenBits(int copyLen, ref uint cmd, out int nBits)
    {
        int code, nExtra;
        uint extra;
        if (copyLen < 10)
        {
            code = copyLen + 14;
            nExtra = 0;
            extra = 0;
        }
        else
        {
            int tail = copyLen - 6;
            nExtra = Log2Floor((uint)tail) - 1;
            int prefix = tail >> nExtra;
            code = (nExtra << 1) + prefix + 20;
            extra = (uint)(tail - (prefix << nExtra));
        }
        Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
        uint c = Unsafe.Add(ref cmd, (nuint)(uint)code);
        int depth = (int)(c >> 16);
        nBits = depth + nExtra;
        return ((ulong)extra << depth) | (c & 0xFFFF);
    }

    /// <summary>The implicit-last-distance copy code and extra bits <see cref="EmitCopyLenLastDistance"/> writes for lengths below 72.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ShortCopyLenLastDistanceBits(int copyLen, ref uint cmd, out int nBits)
    {
        int code, nExtra;
        uint extra;
        if (copyLen < 12)
        {
            code = copyLen - 4;
            nExtra = 0;
            extra = 0;
        }
        else
        {
            int tail = copyLen - 8;
            nExtra = Log2Floor((uint)tail) - 1;
            int prefix = tail >> nExtra;
            code = (nExtra << 1) + prefix + 4;
            extra = (uint)(tail - (prefix << nExtra));
        }
        Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
        uint c = Unsafe.Add(ref cmd, (nuint)(uint)code);
        int depth = (int)(c >> 16);
        nBits = depth + nExtra;
        return ((ulong)extra << depth) | (c & 0xFFFF);
    }

    private static long EmitLongInsertLen(int insertLen, ref uint cmd, ref byte st, long bp)
    {
        if (insertLen < 22594)
        {
            Unsafe.Add(ref cmd, 128 + 62)++;
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, 62), 14, (uint)(insertLen - 6210));
        }
        Unsafe.Add(ref cmd, 128 + 63)++;
        return PutCode(ref st, bp, Unsafe.Add(ref cmd, 63), 24, (uint)(insertLen - 22594));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EmitCopyLen(int copyLen, ref uint cmd, ref byte st, long bp)
    {
        if (copyLen < 10)
        {
            int code = copyLen + 14;
            Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)code));
        }
        if (copyLen < 134)
        {
            int tail = copyLen - 6;
            int nbits = Log2Floor((uint)tail) - 1;
            int prefix = tail >> nbits;
            int code = (nbits << 1) + prefix + 20;
            Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)code), nbits, (uint)(tail - (prefix << nbits)));
        }
        if (copyLen < 2118)
        {
            int tail = copyLen - 70;
            int nbits = Log2Floor((uint)tail);
            int code = nbits + 28;
            Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)code), nbits, (uint)(tail - (1 << nbits)));
        }
        Unsafe.Add(ref cmd, 128 + 39)++;
        return PutCode(ref st, bp, Unsafe.Add(ref cmd, 39), 24, (uint)(copyLen - 2118));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EmitCopyLenLastDistance(int copyLen, ref uint cmd, ref byte st, long bp)
    {
        if (copyLen < 12)
        {
            int code = copyLen - 4;
            Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)code));
        }
        if (copyLen < 72)
        {
            int tail = copyLen - 8;
            int nbits = Log2Floor((uint)tail) - 1;
            int prefix = tail >> nbits;
            int code = (nbits << 1) + prefix + 4;
            Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)code), nbits, (uint)(tail - (prefix << nbits)));
        }
        // Long copies have no implicit-distance command code: an explicit "last distance" symbol follows.
        if (copyLen < 136)
        {
            int tail = copyLen - 8;
            int code = (tail >> 5) + 30;
            Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
            Unsafe.Add(ref cmd, 128 + 64)++;
            bp = PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)code), 5, (uint)(tail & 31));
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, 64));
        }
        if (copyLen < 2120)
        {
            int tail = copyLen - 72;
            int nbits = Log2Floor((uint)tail);
            int code = nbits + 28;
            Unsafe.Add(ref cmd, (nuint)(uint)(128 + code))++;
            Unsafe.Add(ref cmd, 128 + 64)++;
            bp = PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)code), nbits, (uint)(tail - (1 << nbits)));
            return PutCode(ref st, bp, Unsafe.Add(ref cmd, 64));
        }
        Unsafe.Add(ref cmd, 128 + 39)++;
        Unsafe.Add(ref cmd, 128 + 64)++;
        bp = PutCode(ref st, bp, Unsafe.Add(ref cmd, 39), 24, (uint)(copyLen - 2120));
        return PutCode(ref st, bp, Unsafe.Add(ref cmd, 64));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EmitDistance(int distance, ref uint cmd, ref byte st, long bp)
    {
        int d = distance + 3;
        int nbits = Log2Floor((uint)d) - 1;
        int prefix = (d >> nbits) & 1;
        int offset = (2 + prefix) << nbits;
        int distcode = 2 * (nbits - 1) + prefix + 80;
        Unsafe.Add(ref cmd, (nuint)(uint)(128 + distcode))++;
        return PutCode(ref st, bp, Unsafe.Add(ref cmd, (nuint)(uint)distcode), nbits, (uint)(d - offset));
    }

    /// <summary>Metablock header: not last, MNIBBLES and MLEN - 1, then the uncompressed flag.</summary>
    private static long PutMetaBlockHeader(ref byte st, long bp, int length, bool uncompressed)
    {
        int nibbles = length <= 1 << 16 ? 4 : length <= 1 << 20 ? 5 : 6;
        bp = BitWriter.Put(ref st, bp, 3, (ulong)(nibbles - 4) << 1);   // ISLAST = 0, MNIBBLES
        bp = BitWriter.Put(ref st, bp, nibbles * 4, (ulong)(length - 1));
        return BitWriter.Put(ref st, bp, 1, uncompressed ? 1UL : 0UL);
    }

    /// <summary>Overwrites <paramref name="nBits"/> bits at <paramref name="pos"/> (reference UpdateBits).</summary>
    private static void UpdateBits(int nBits, uint bits, long pos, byte[] array)
    {
        while (nBits > 0)
        {
            int bytePos = (int)(pos >> 3);
            int unchanged = (int)(pos & 7);
            int changed = Math.Min(nBits, 8 - unchanged);
            int totalBits = unchanged + changed;
            uint mask = ~((1u << totalBits) - 1u) | ((1u << unchanged) - 1u);
            uint keep = array[bytePos] & mask;
            uint put = bits & ((1u << changed) - 1u);
            array[bytePos] = (byte)((put << unchanged) | keep);
            nBits -= changed;
            bits >>= changed;
            pos += changed;
        }
    }

    /// <summary>
    /// Counts bytes into <paramref name="histogram"/>, which is clear on entry. Longer inputs go to four tables in
    /// turn, so runs of one byte do not wait for the previous increment of the same counter.
    /// </summary>
    private static void CountBytes(ref byte data, int length, uint[] histogram)
    {
        ref uint h = ref MemoryMarshal.GetReference(histogram.AsSpan(0, 256));
        int i = 0;
        if (length >= 1024)
        {
            Span<uint> stripes = stackalloc uint[3 * 256];
            stripes.Clear();
            ref uint h1 = ref MemoryMarshal.GetReference(stripes);
            ref uint h2 = ref Unsafe.Add(ref h1, 256);
            ref uint h3 = ref Unsafe.Add(ref h1, 512);
            for (; i + 8 <= length; i += 8)
            {
                ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref data, (nuint)(uint)i));
                Unsafe.Add(ref h, (nuint)(byte)w)++;
                Unsafe.Add(ref h1, (nuint)(byte)(w >> 8))++;
                Unsafe.Add(ref h2, (nuint)(byte)(w >> 16))++;
                Unsafe.Add(ref h3, (nuint)(byte)(w >> 24))++;
                Unsafe.Add(ref h, (nuint)(byte)(w >> 32))++;
                Unsafe.Add(ref h1, (nuint)(byte)(w >> 40))++;
                Unsafe.Add(ref h2, (nuint)(byte)(w >> 48))++;
                Unsafe.Add(ref h3, (nuint)(w >> 56))++;
            }
            for (int k = 0; k < 256; k++) Unsafe.Add(ref h, (nuint)(uint)k) += Unsafe.Add(ref h1, (nuint)(uint)k) + Unsafe.Add(ref h2, (nuint)(uint)k) + Unsafe.Add(ref h3, (nuint)(uint)k);
        }
        for (; i < length; i++) Unsafe.Add(ref h, (nuint)Unsafe.Add(ref data, (nuint)(uint)i))++;
    }

    /// <summary>Adds twice min(count, 11) to every count; returns the total added.</summary>
    private static uint TripleFirstSamples(uint[] histogram)
    {
        uint added = 0;
        int i = 0;
#if !NETSTANDARD2_0
        ref uint h = ref MemoryMarshal.GetReference(histogram.AsSpan(0, 256));
        Vector256<uint> total = Vector256<uint>.Zero;
        for (; i < 256; i += 8)
        {
            Vector256<uint> v = Vector256.LoadUnsafe(ref h, (nuint)(uint)i);
            Vector256<uint> adjust = Vector256.Min(v, Vector256.Create(11u)) << 1;
            total += adjust;
            (v + adjust).StoreUnsafe(ref h, (nuint)(uint)i);
        }
        added = Vector256.Sum(total);
#endif
        for (; i < 256; i++)
        {
            uint adjust = 2 * Math.Min(histogram[i], 11u);
            histogram[i] += adjust;
            added += adjust;
        }
        return added;
    }

    /// <summary>
    /// Builds the literal code from the block's bytes (a sample for long blocks) and stores it; returns the estimated
    /// cost in millibytes per literal (reference BuildAndStoreLiteralPrefixCode).
    /// </summary>
    private int BuildAndStoreLiteralPrefixCode(OnePassState s, int inputIdx, int inputSize)
    {
        uint[] histogram = s.Histogram;
        Array.Clear(histogram, 0, 256);
        ref byte b = ref MemoryMarshal.GetReference(_buf.AsSpan());
        long histogramTotal;
        if (inputSize < 1 << 15)
        {
            CountBytes(ref Unsafe.Add(ref b, (nuint)(uint)inputIdx), inputSize, histogram);
            // The first 11 samples weigh three times: the LZ77 phase flattens the literal histogram.
            histogramTotal = inputSize + TripleFirstSamples(histogram);
        }
        else
        {
            const int sampleRate = 29;
            for (int i = 0; i < inputSize; i += sampleRate) ++histogram[Unsafe.Add(ref b, inputIdx + i)];
            histogramTotal = (inputSize + sampleRate - 1) / sampleRate;
            for (int i = 0; i < 256; ++i)
            {
                // A sample cannot rule a symbol out, so every symbol gets a code.
                uint adjust = 1 + 2 * Math.Min(histogram[i], 11u);
                histogram[i] += adjust;
                histogramTotal += adjust;
            }
        }
        long literalRatio = HuffmanEncoder.BuildAndStoreHuffmanTree(histogram, 256, s.Codes.AsSpan(256, 256), _writer);
        return (int)(literalRatio * 125 / histogramTotal);
    }

    /// <summary>
    /// Builds the command and distance codes from the command histogram and stores them (reference
    /// BuildAndStoreCommandPrefixCode). The compact alphabet is permuted relative to the full one, so the
    /// canonical codes are assigned in the full alphabet's order.
    /// </summary>
    private static void BuildAndStoreCommandPrefixCode(OnePassState s, BitWriter w)
    {
        ReadOnlySpan<uint> histogram = s.Codes.AsSpan(128, 128);
        byte[] depth = s.CmdDepth;
        byte[] tmpDepth = s.TmpDepth;
        uint[] tmpCodes = s.TmpCodes;
        uint[] codes = s.Codes;
        byte[] d64 = s.Depth64;
        Array.Clear(tmpDepth, 0, Constants.NumCommandSymbols);
        HuffmanEncoder.CreateHuffmanTree(histogram.Slice(0, 64), 15, d64);
        Array.Copy(d64, 0, depth, 0, 64);
        HuffmanEncoder.CreateHuffmanTree(histogram.Slice(64, 64), 14, d64);
        Array.Copy(d64, 0, depth, 64, 64);
        Array.Copy(depth, 0, tmpDepth, 0, 24);
        Array.Copy(depth, 40, tmpDepth, 24, 8);
        Array.Copy(depth, 24, tmpDepth, 32, 8);
        Array.Copy(depth, 48, tmpDepth, 40, 8);
        Array.Copy(depth, 32, tmpDepth, 48, 8);
        Array.Copy(depth, 56, tmpDepth, 56, 8);
        HuffmanEncoder.ConvertDepthsToCodes(tmpDepth, 0, 64, tmpCodes);
        Array.Copy(tmpCodes, 0, codes, 0, 24);
        Array.Copy(tmpCodes, 32, codes, 24, 8);
        Array.Copy(tmpCodes, 48, codes, 32, 8);
        Array.Copy(tmpCodes, 24, codes, 40, 8);
        Array.Copy(tmpCodes, 40, codes, 48, 8);
        Array.Copy(tmpCodes, 56, codes, 56, 8);
        HuffmanEncoder.ConvertDepthsToCodes(depth, 64, 64, codes.AsSpan(64, 64));

        // The depths in the full command alphabet.
        Array.Clear(tmpDepth, 0, 64);
        Array.Copy(depth, 0, tmpDepth, 0, 8);
        Array.Copy(depth, 8, tmpDepth, 64, 8);
        Array.Copy(depth, 16, tmpDepth, 128, 8);
        Array.Copy(depth, 24, tmpDepth, 192, 8);
        Array.Copy(depth, 32, tmpDepth, 384, 8);
        for (int i = 0; i < 8; ++i)
        {
            tmpDepth[128 + 8 * i] = depth[40 + i];
            tmpDepth[256 + 8 * i] = depth[48 + i];
            tmpDepth[448 + 8 * i] = depth[56 + i];
        }
        HuffmanEncoder.StoreHuffmanTree(tmpDepth, Constants.NumCommandSymbols, w);
        HuffmanEncoder.StoreHuffmanTree(depth.AsSpan(64, 64), 64, w);
    }

    /// <summary>Whether the next chunk can keep the current literal code (reference ShouldMergeBlock).</summary>
    private bool ShouldMergeBlock(OnePassState s, int dataIdx, int len)
    {
        uint[] histo = s.Histogram;
        Array.Clear(histo, 0, 256);
        const int sampleRate = 43;
        byte[] buf = _buf;
        for (int i = 0; i < len; i += sampleRate) ++histo[buf[dataIdx + i]];
        int total = (len + sampleRate - 1) / sampleRate;
        double r = (Log2(total) + 0.5) * total + 200;
        uint[] codes = s.Codes;
        for (int i = 0; i < 256; ++i)
        {
            if (histo[i] != 0) r -= histo[i] * ((codes[256 + i] >> 16) + Log2(histo[i]));
        }
        return r >= 0.0;

        static double Log2(double v) => Math.Log(v) * 1.4426950408889634;
    }

    private static bool ShouldUseUncompressedMode(int metablockStart, int nextEmit, int insertLen, int literalRatio)
    {
        int compressed = nextEmit - metablockStart;
        if ((long)compressed * 50 > insertLen) return false;
        return literalRatio > OnePassMinRatio;
    }

    /// <summary>Stores the prepared command code (the stored form of the previous block's trees).</summary>
    private void StorePreparedCommandCode(OnePassState s)
    {
        byte[] code = s.StoredCmdCode;
        int numBits = s.StoredCmdCodeBits;
        int i = 0;
        for (; i + 7 < numBits; i += 8) _writer.WriteBits(8, code[i >> 3]);
        _writer.WriteBits(numBits & 7, code[numBits >> 3]);
    }

    /// <summary>
    /// Compresses the pending block in one pass (reference BrotliCompressFragmentFast). Metablocks start at 96 KB and
    /// grow in 64 KB steps while the literal code still fits, up to 1 MB.
    /// </summary>
    private void EmitOnePass(int length, bool isLast)
    {
        OnePassState s = _onePass!;
        long start = _streamPos;
        long initialBit = _writer.BitPosition;
        int inputIdx = Index(start);
        int inputSize = length;
        int shift = 64 - _hashBits;

        int blockSize = Math.Min(inputSize, OnePassFirstBlockSize);
        int totalBlockSize = blockSize;
        int metablockStart = inputIdx;
        // The MLEN field of the metablock header, kept so a merged metablock can grow in place.
        long mlenBit = StartOnePassMetaBlock(blockSize);
        int literalRatio = BuildAndStoreLiteralPrefixCode(s, inputIdx, blockSize);
        StorePreparedCommandCode(s);

        int nextEmit = inputIdx;
        for (;;)
        {
            // A chunk of [inputIdx, inputIdx + blockSize) under the current codes; each starts a fresh histogram.
            uint[] codes = s.Codes;
            for (int k = 0; k < 128; k++) codes[128 + k] = CmdHistoSeed[k];
            int ipEnd = inputIdx + blockSize;
            // Literals carried over from a merged chunk are written here too; a code is at most 15 bits and a
            // five-byte match at most about 70 bits, so three bytes per input byte is a safe bound.
            _writer.Reserve(3 * (ipEnd - nextEmit) + 1024);
            long bp = shift == 64 - 16
                ? OnePassCommands<TableBits16>(ref MemoryMarshal.GetReference(_buf.AsSpan()), ref MemoryMarshal.GetReference(_head.AsSpan()),
                    ref MemoryMarshal.GetReference(codes.AsSpan()), ref MemoryMarshal.GetReference(_writer.Storage.AsSpan()), _writer.BitPosition,
                    inputIdx, blockSize, inputSize, nextEmit, shift, _maxBackward, metablockStart, literalRatio, out nextEmit, out int switchBase)
                : shift == 64 - 15
                ? OnePassCommands<TableBits15>(ref MemoryMarshal.GetReference(_buf.AsSpan()), ref MemoryMarshal.GetReference(_head.AsSpan()),
                    ref MemoryMarshal.GetReference(codes.AsSpan()), ref MemoryMarshal.GetReference(_writer.Storage.AsSpan()), _writer.BitPosition,
                    inputIdx, blockSize, inputSize, nextEmit, shift, _maxBackward, metablockStart, literalRatio, out nextEmit, out switchBase)
                : OnePassCommands<TableBitsAny>(ref MemoryMarshal.GetReference(_buf.AsSpan()), ref MemoryMarshal.GetReference(_head.AsSpan()),
                    ref MemoryMarshal.GetReference(codes.AsSpan()), ref MemoryMarshal.GetReference(_writer.Storage.AsSpan()), _writer.BitPosition,
                    inputIdx, blockSize, inputSize, nextEmit, shift, _maxBackward, metablockStart, literalRatio, out nextEmit, out switchBase);
            _writer.SetBitPosition(bp);
            if (switchBase >= 0)
            {
                // A long literal run in data the literal code barely compresses: store what this metablock covered
                // so far uncompressed and start a new metablock at the match.
                _writer.Truncate(mlenBit - 3);
                StoreUncompressedMetaBlock(_buf.AsSpan(metablockStart, switchBase - metablockStart), false);
                inputSize -= switchBase - inputIdx;
                inputIdx = switchBase;
                nextEmit = inputIdx;
            }
            else
            {
                inputIdx += blockSize;
                inputSize -= blockSize;
                blockSize = Math.Min(inputSize, OnePassMergeBlockSize);
                if (inputSize > 0 && totalBlockSize + blockSize <= OnePassMaxMergedSize && ShouldMergeBlock(s, inputIdx, blockSize))
                {
                    // Keep the codes and extend this metablock: MLEN has five nibbles either way. The literals after
                    // the last match carry over into the next chunk.
                    totalBlockSize += blockSize;
                    UpdateBits(20, (uint)(totalBlockSize - 1), mlenBit, _writer.Storage);
                    continue;
                }
                // The remaining bytes as literals.
                if (nextEmit < ipEnd)
                {
                    int insert = ipEnd - nextEmit;
                    if (insert >= 6210 && ShouldUseUncompressedMode(metablockStart, nextEmit, insert, literalRatio))
                    {
                        _writer.Truncate(mlenBit - 3);
                        StoreUncompressedMetaBlock(_buf.AsSpan(metablockStart, ipEnd - metablockStart), false);
                    }
                    else
                    {
                        _writer.Reserve(2 * insert + 64);
                        ref byte st = ref MemoryMarshal.GetReference(_writer.Storage.AsSpan());
                        ref uint cmd = ref MemoryMarshal.GetReference(codes.AsSpan());
                        bp = _writer.BitPosition;
                        bp = insert < 6210
                            ? EmitInsertLen(insert, ref cmd, ref st, bp)
                            : EmitLongInsertLen(insert, ref cmd, ref st, bp);
                        bp = BitWriter.PutLiterals(ref st, bp, ref MemoryMarshal.GetReference(_buf.AsSpan()), nextEmit, insert, ref Unsafe.Add(ref cmd, 256));
                        _writer.SetBitPosition(bp);
                    }
                }
                nextEmit = ipEnd;
            }
            if (inputSize <= 0) break;
            // A new metablock with a new literal code and the command code from this block's statistics.
            metablockStart = inputIdx;
            blockSize = Math.Min(inputSize, OnePassFirstBlockSize);
            totalBlockSize = blockSize;
            mlenBit = StartOnePassMetaBlock(blockSize);
            literalRatio = BuildAndStoreLiteralPrefixCode(s, inputIdx, blockSize);
            BuildAndStoreCommandPrefixCode(s, _writer);
        }

        if (!isLast)
        {
            // The command code for the next block, from this block's statistics, kept in its stored form.
            var cw = new BitWriter(System.Buffers.ArrayPool<byte>.Shared, 1024);
            BuildAndStoreCommandPrefixCode(s, cw);
            int n = cw.ByteLength;
            if (s.StoredCmdCode.Length < n + 1)
            {
                s.StoredCmdCode = new byte[n + 16];
            }
            Array.Copy(cw.Storage, s.StoredCmdCode, n);
            s.StoredCmdCodeBits = (int)cw.BitPosition;
            cw.Dispose();
        }

        // If the output is larger than a single uncompressed block, rewrite it as one.
        if (_writer.BitPosition - initialBit > 31 + ((long)length << 3) && length <= Constants.MaxMetablockSize)
        {
            _writer.Truncate(initialBit);
            StoreUncompressedMetaBlock(_buf.AsSpan(Index(start), length), false);
        }
        if (isLast) WriteLastEmptyBlock();
        _streamPos = start + length;
    }

    /// <summary>Writes a metablock header and the empty block-split and context section; returns the MLEN position.</summary>
    private long StartOnePassMetaBlock(int blockSize)
    {
        _writer.Reserve(64);
        long mlenBit = _writer.BitPosition + 3;
        ref byte st = ref MemoryMarshal.GetReference(_writer.Storage.AsSpan());
        long bp = PutMetaBlockHeader(ref st, _writer.BitPosition, blockSize, false);
        bp = BitWriter.Put(ref st, bp, 13, 0);   // no block splits, no contexts, NPOSTFIX 0, NDIRECT 0
        _writer.SetBitPosition(bp);
        return mlenBit;
    }

    /// <summary>
    /// The one-pass parse of one chunk: finds five-byte matches and writes commands and literals as it goes.
    /// Returns the bit position; <paramref name="switchBase"/> is the match position at which the metablock should
    /// switch to uncompressed storage, or -1. Every value lives in a local; the table holds buffer indexes.
    /// </summary>
    private static long OnePassCommands<TBits>(ref byte b, ref int table, ref uint codes, ref byte st, long bp,
        int inputIdx, int blockSize, int inputSize, int nextEmit, int shiftIn, int maxDistance, int metablockStart, int literalRatio,
        out int nextEmitOut, out int switchBase) where TBits : struct, ITableBits
    {
        // A constant for the common 15-bit table, so the shift does not take a register in the loop.
        int shift = default(TBits).Shift(shiftIn);
        switchBase = -1;
        int ip = inputIdx;
        int lastDistance = -1;
        int ipEnd = inputIdx + blockSize;
        if (blockSize < Constants.WindowGap)
        {
            nextEmitOut = nextEmit;
            return bp;
        }
        // The last 16 bytes of the input stay literals; other chunks keep a margin of one minimum match, which
        // also keeps every eight-byte load inside the block.
        int ipLimit = inputIdx + Math.Min(blockSize - OnePassMinMatch, inputSize - Constants.WindowGap);
        int nextHash = OnePassHash(Read64U(ref b, ++ip), shift);
        for (;;)
        {
            // Step 1: scan for a five-byte match, stepping further apart the longer nothing is found.
            uint skip = 32;
            int nextIp = ip;
            int candidate;
        Trawl:
            do
            {
                int hash = nextHash;
                int bytesBetweenHashLookups = (int)(skip++ >> 5);
                ip = nextIp;
                nextIp = ip + bytesBetweenHashLookups;
                if (nextIp > ipLimit) goto Done;
                nextHash = OnePassHash(Read64U(ref b, nextIp), shift);
                candidate = ip - lastDistance;
                if (OnePassIsMatch(ref b, ip, candidate) && candidate < ip)
                {
                    Unsafe.Add(ref table, (nuint)(uint)(hash)) = ip;
                    break;
                }
                candidate = Unsafe.Add(ref table, (nuint)(uint)(hash));
                Unsafe.Add(ref table, (nuint)(uint)(hash)) = ip;
            }
            while (!OnePassIsMatch(ref b, ip, candidate));
            if (ip - candidate > maxDistance) goto Trawl;

            // Step 2: emit the match with the literals before it, then look for another match right after.
            {
                int matchBase = ip;
                int matched = OnePassMinMatch + MatchLength(ref Unsafe.Add(ref b, (nuint)(uint)(candidate + OnePassMinMatch)), ref Unsafe.Add(ref b, (nuint)(uint)(ip + OnePassMinMatch)), ipEnd - ip - OnePassMinMatch);
                int distance = matchBase - candidate;
                int insert = matchBase - nextEmit;
                ip += matched;
                // Each part of the command goes out with the next in one write where it fits, so no part waits for
                // the previous part's store to be read back.
                if (insert < 6210)
                {
                    ulong ib = InsertLenBits(insert, ref codes, out int inb);
                    bp = BitWriter.PutLiterals(ref st, bp, ib, inb, ref b, nextEmit, insert, ref Unsafe.Add(ref codes, 256));
                }
                else if (ShouldUseUncompressedMode(metablockStart, nextEmit, insert, literalRatio))
                {
                    switchBase = matchBase;
                    goto Done;
                }
                else
                {
                    bp = EmitLongInsertLen(insert, ref codes, ref st, bp);
                    bp = BitWriter.PutLiterals(ref st, bp, ref b, nextEmit, insert, ref Unsafe.Add(ref codes, 256));
                }
                ulong dv;
                int dn;
                if (distance == lastDistance)
                {
                    Unsafe.Add(ref codes, 128 + 64)++;
                    uint lc = Unsafe.Add(ref codes, 64);
                    dv = lc & 0xFFFF;
                    dn = (int)(lc >> 16);
                }
                else
                {
                    dv = DistanceBits(distance, ref codes, out dn);
                    lastDistance = distance;
                }
                if (matched < 72)
                {
                    ulong cv = ShortCopyLenLastDistanceBits(matched, ref codes, out int cn);
                    if (dn + cn <= 56)
                    {
                        bp = BitWriter.Put(ref st, bp, dn + cn, dv | (cv << dn));
                    }
                    else
                    {
                        bp = BitWriter.Put(ref st, bp, dn, dv);
                        bp = BitWriter.Put(ref st, bp, cn, cv);
                    }
                }
                else
                {
                    bp = BitWriter.Put(ref st, bp, dn, dv);
                    bp = EmitCopyLenLastDistance(matched, ref codes, ref st, bp);
                }
                nextEmit = ip;
                if (ip >= ipLimit) goto Done;
                // Hash some positions inside the copy before continuing at its end.
                ulong inputBytes = Read64U(ref b, ip - 3);
                int curHash = OnePassHashAt(inputBytes, 3, shift);
                Unsafe.Add(ref table, (nuint)(uint)(OnePassHashAt(inputBytes, 0, shift))) = ip - 3;
                Unsafe.Add(ref table, (nuint)(uint)(OnePassHashAt(inputBytes, 1, shift))) = ip - 2;
                Unsafe.Add(ref table, (nuint)(uint)(OnePassHashAt(inputBytes, 2, shift))) = ip - 1;
                candidate = Unsafe.Add(ref table, (nuint)(uint)(curHash));
                Unsafe.Add(ref table, (nuint)(uint)(curHash)) = ip;
            }
            while (OnePassIsMatch(ref b, ip, candidate))
            {
                // Another match immediately: no literals in between.
                int matchBase = ip;
                int matched = OnePassMinMatch + MatchLength(ref Unsafe.Add(ref b, (nuint)(uint)(candidate + OnePassMinMatch)), ref Unsafe.Add(ref b, (nuint)(uint)(ip + OnePassMinMatch)), ipEnd - ip - OnePassMinMatch);
                if (ip - candidate > maxDistance) break;
                ip += matched;
                lastDistance = matchBase - candidate;
                if (matched < 134)
                {
                    ulong cv = ShortCopyLenBits(matched, ref codes, out int cn);
                    ulong dv = DistanceBits(lastDistance, ref codes, out int dn);
                    if (cn + dn <= 56)
                    {
                        bp = BitWriter.Put(ref st, bp, cn + dn, cv | (dv << cn));
                    }
                    else
                    {
                        bp = BitWriter.Put(ref st, bp, cn, cv);
                        bp = BitWriter.Put(ref st, bp, dn, dv);
                    }
                }
                else
                {
                    bp = EmitCopyLen(matched, ref codes, ref st, bp);
                    bp = EmitDistance(lastDistance, ref codes, ref st, bp);
                }
                nextEmit = ip;
                if (ip >= ipLimit) goto Done;
                ulong inputBytes = Read64U(ref b, ip - 3);
                int curHash = OnePassHashAt(inputBytes, 3, shift);
                Unsafe.Add(ref table, (nuint)(uint)(OnePassHashAt(inputBytes, 0, shift))) = ip - 3;
                Unsafe.Add(ref table, (nuint)(uint)(OnePassHashAt(inputBytes, 1, shift))) = ip - 2;
                Unsafe.Add(ref table, (nuint)(uint)(OnePassHashAt(inputBytes, 2, shift))) = ip - 1;
                candidate = Unsafe.Add(ref table, (nuint)(uint)(curHash));
                Unsafe.Add(ref table, (nuint)(uint)(curHash)) = ip;
            }
            nextHash = OnePassHash(Read64U(ref b, ++ip), shift);
        }
    Done:
        nextEmitOut = nextEmit;
        return bp;
    }

    /// <summary>The one-pass table's hash shift, as a type argument so the common size is a JIT constant.</summary>
    private interface ITableBits
    {
        int Shift(int shift);
    }

    private struct TableBits15 : ITableBits
    {
        public int Shift(int shift) => 64 - 15;
    }

    private struct TableBits16 : ITableBits
    {
        public int Shift(int shift) => 64 - 16;
    }

    private struct TableBitsAny : ITableBits
    {
        public int Shift(int shift) => shift;
    }

    /// <summary>Length of the common prefix of <paramref name="x"/> and <paramref name="y"/>, at most <paramref name="max"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchLength(ref byte x, ref byte y, int max)
    {
        int i = 0;
        for (; i + 8 <= max; i += 8)
        {
            ulong diff = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref x, i)) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref y, i));
            if (diff != 0) return i + (BitConverter.IsLittleEndian ? TrailingZeroCount(diff) : LeadingZeroCount(diff)) / 8;
        }
        while (i < max && Unsafe.Add(ref x, i) == Unsafe.Add(ref y, i)) i++;
        return i;
    }
}
