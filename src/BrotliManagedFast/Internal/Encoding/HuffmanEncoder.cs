using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if !NETSTANDARD2_0
using System.Numerics;
using System.Runtime.Intrinsics;
#endif

namespace BrotliManagedFast.Internal;

/// <summary>
/// Length-limited Huffman code construction and serialisation of prefix codes into the bit stream. Everything after
/// the histogram works on the list of symbols in use, since a small block uses few of the 704 command symbols.
/// </summary>
internal static class HuffmanEncoder
{
    private const int MaxDepth = 15;

    /// <summary>Per-thread scratch buffers so building a code allocates nothing.</summary>
    private sealed class Scratch
    {
        public const int MaxAlphabet = 1200;
        public readonly uint[] Counts = new uint[2 * MaxAlphabet + 1];
        public readonly ushort[] Parents = new ushort[2 * MaxAlphabet + 1];
        public readonly byte[] NodeDepths = new byte[2 * MaxAlphabet + 1];
        public readonly ulong[] SortKeys = new ulong[MaxAlphabet];
        public readonly ushort[] Used = new ushort[MaxAlphabet];
        public readonly byte[] Depths = new byte[MaxAlphabet];
        public readonly ushort[] Lengths = new ushort[MaxAlphabet];
        public readonly byte[] LengthDepths = new byte[Constants.CodeLengthCodes];
        public readonly uint[] LengthCodes = new uint[Constants.CodeLengthCodes];
        public readonly ushort[] LengthUsed = new ushort[Constants.CodeLengthCodes];
    }

    [ThreadStatic]
    private static Scratch? t_scratch;

    private static Scratch GetScratch() => t_scratch ??= new Scratch();

    /// <summary>Lists the symbols with a nonzero count, ascending; returns their number.</summary>
    public static int CollectUsed(ReadOnlySpan<uint> histogram, Span<ushort> used)
    {
        if (histogram.Length > used.Length) throw new ArgumentOutOfRangeException(nameof(histogram));
        ref uint h = ref MemoryMarshal.GetReference(histogram);
        ref ushort u = ref MemoryMarshal.GetReference(used);
        int n = 0;
        int i = 0;
#if !NETSTANDARD2_0
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + 8 <= histogram.Length; i += 8)
            {
                uint mask = ~Vector256.Equals(Vector256.LoadUnsafe(ref h, (nuint)(uint)i), Vector256<uint>.Zero).ExtractMostSignificantBits() & 0xFF;
                for (; mask != 0; mask &= mask - 1) Unsafe.Add(ref u, (nuint)(uint)n++) = (ushort)(i + BitOperations.TrailingZeroCount(mask));
            }
        }
#endif
        for (; i < histogram.Length; i++)
        {
            if (Unsafe.Add(ref h, (nuint)(uint)i) != 0) Unsafe.Add(ref u, (nuint)(uint)n++) = (ushort)i;
        }
        return n;
    }

    /// <summary>Lists the symbols with a nonzero depth, ascending; returns their number.</summary>
    private static int CollectUsed(ReadOnlySpan<byte> depths, ushort[] used)
    {
        int n = 0;
        int i = 0;
        for (; i + 8 <= depths.Length; i += 8)
        {
            if (MemoryMarshal.Read<ulong>(depths.Slice(i)) == 0) continue;
            for (int k = i; k < i + 8; k++) if (depths[k] != 0) used[n++] = (ushort)k;
        }
        for (; i < depths.Length; i++) if (depths[i] != 0) used[n++] = (ushort)i;
        return n;
    }

    /// <summary>
    /// Code lengths of at most <paramref name="treeLimit"/> bits for the <paramref name="n"/> listed symbols, written
    /// to <paramref name="depth"/> at each symbol's index. A lone symbol gets length 1.
    /// </summary>
    private static void BuildDepths(Scratch scratch, ReadOnlySpan<uint> histogram, ushort[] used, int n, int treeLimit, byte[] depth)
    {
        if (n == 1) depth[used[0]] = 1;
        if (n <= 1) return;
        ulong[] keys = scratch.SortKeys;
        uint[] counts = scratch.Counts;
        ushort[] parents = scratch.Parents;
        byte[] nodeDepths = scratch.NodeDepths;
        for (uint countLimit = 1; ; countLimit *= 2)
        {
            // Leaves by count, then by descending symbol, the reference's order: packed keys, the count above the
            // complemented symbol. Symbols are distinct, so there are no ties and any sort gives the same result.
            for (int i = 0; i < n; i++)
            {
                int symbol = used[i];
                keys[i] = ((ulong)Math.Max(histogram[symbol], countLimit) << 16) | (ushort)~symbol;
            }
            SortKeys(keys, n);
            // Two queues, both in ascending order: the leaves at [0, n) and the inner nodes from n + 1, each followed
            // by a sentinel no count reaches.
            for (int i = 0; i < n; i++) counts[i] = (uint)(keys[i] >> 16);
            counts[n] = uint.MaxValue;
            counts[n + 1] = uint.MaxValue;
            int leaf = 0;
            int inner = n + 1;
            int root = 2 * n - 1;
            for (int node = n + 1; node <= root; node++)
            {
                int left = counts[leaf] <= counts[inner] ? leaf++ : inner++;
                int right = counts[leaf] <= counts[inner] ? leaf++ : inner++;
                counts[node] = counts[left] + counts[right];
                counts[node + 1] = uint.MaxValue;
                parents[left] = (ushort)node;
                parents[right] = (ushort)node;
            }
            // A parent always has the higher index, so one pass from the root down settles every depth. A tree of
            // more than 255 levels would need more input than a count can hold.
            nodeDepths[root] = 0;
            for (int node = root - 1; node > n; node--) nodeDepths[node] = (byte)(nodeDepths[parents[node]] + 1);
            int deepest = 0;
            for (int i = 0; i < n; i++)
            {
                int d = nodeDepths[parents[i]] + 1;
                deepest = Math.Max(deepest, d);
                depth[(ushort)~(uint)keys[i]] = (byte)d;
            }
            if (deepest <= treeLimit) return;
        }
    }

    private static void SortKeys(ulong[] keys, int n)
    {
        if (n > 32)
        {
            Array.Sort(keys, 0, n);
            return;
        }
        for (int i = 1; i < n; i++)
        {
            ulong k = keys[i];
            int j = i - 1;
            for (; (uint)j < (uint)keys.Length && keys[j] > k; j--) keys[j + 1] = keys[j];
            keys[j + 1] = k;
        }
    }

    /// <summary>
    /// Builds code lengths (depths) limited to <paramref name="treeLimit"/> bits from <paramref name="histogram"/>.
    /// Symbols with zero count get depth 0. A single used symbol gets depth 1 (caller handles the single-symbol case).
    /// </summary>
    public static void CreateHuffmanTree(ReadOnlySpan<uint> histogram, int treeLimit, byte[] depth)
    {
        Array.Clear(depth, 0, histogram.Length);
        Scratch scratch = GetScratch();
        BuildDepths(scratch, histogram, scratch.Used, CollectUsed(histogram, scratch.Used), treeLimit, depth);
    }

    private static ReadOnlySpan<byte> ReversedNibbles => new byte[] { 0x0, 0x8, 0x4, 0xC, 0x2, 0xA, 0x6, 0xE, 0x1, 0x9, 0x5, 0xD, 0x3, 0xB, 0x7, 0xF };

    private static readonly byte[] ReversedBytes = BuildReversedBytes();

    private static byte[] BuildReversedBytes()
    {
        var table = new byte[256];
        for (int i = 0; i < 256; i++) table[i] = (byte)((ReversedNibbles[i & 15] << 4) | ReversedNibbles[i >> 4]);
        return table;
    }

    /// <summary>
    /// Assigns canonical codes, bit-reversed for LSB-first writing, to the listed symbols:
    /// (depth &lt;&lt; 16) | bits at each symbol's index.
    /// </summary>
    private static void AssignCodes(byte[] depth, int offset, ReadOnlySpan<ushort> used, Span<uint> codes)
    {
        Span<int> nextCode = stackalloc int[MaxDepth + 2];
        nextCode.Clear();
        foreach (ushort symbol in used) nextCode[depth[offset + symbol] + 1]++;
        int code = 0;
        // Turns the count of length d, held at d + 1, into the first code of length d + 1.
        for (int d = 1; d <= MaxDepth; d++)
        {
            int next = (code + nextCode[d + 1]) << 1;
            nextCode[d] = code;
            code = next;
        }
        byte[] reversed = ReversedBytes;
        foreach (ushort symbol in used)
        {
            int d = depth[offset + symbol];
            uint c = (uint)nextCode[d]++;
            uint r = ((uint)reversed[(byte)c] << 8) | reversed[(byte)(c >> 8)];
            codes[symbol] = ((uint)d << 16) | (r >> (16 - d));
        }
    }

    /// <summary>Canonical codes, (depth &lt;&lt; 16) | bits, for the <paramref name="length"/> depths from <paramref name="offset"/>; unused symbols get zero.</summary>
    public static void ConvertDepthsToCodes(byte[] depth, int offset, int length, Span<uint> codes)
    {
        ushort[] used = GetScratch().Used;
        codes.Slice(0, length).Clear();
        AssignCodes(depth, offset, used.AsSpan(0, CollectUsed(depth.AsSpan(offset, length), used)), codes);
    }

    // ---------------------------------------------------------------- code-length run lengths

    /// <summary>
    /// Appends a repeat of <paramref name="repetitions"/> (at least 3) as code <paramref name="symbol"/> with
    /// <paramref name="extraBits"/> extra bits each, most significant first; extra bits sit above the low byte.
    /// </summary>
    private static int AddRepeat(ushort[] lengths, int size, int symbol, int extraBits, int repetitions)
    {
        int start = size;
        repetitions -= 3;
        for (;;)
        {
            lengths[size++] = (ushort)(symbol | ((repetitions & ((1 << extraBits) - 1)) << 8));
            repetitions >>= extraBits;
            if (repetitions == 0) break;
            --repetitions;
        }
        Array.Reverse(lengths, start, size - start);
        return size;
    }

    /// <summary>
    /// The code lengths up to the last symbol in use as a sequence of code-length symbols, each with its extra bits
    /// above the low byte (the reference's BrotliWriteHuffmanTree); returns the length of the sequence.
    /// </summary>
    private static int WriteCodeLengths(ReadOnlySpan<byte> depth, ReadOnlySpan<ushort> used, bool allowRuns, ushort[] lengths)
    {
        bool runsOfZero = false, runsOfOthers = false;
        if (allowRuns)
        {
            // Runs are worth coding only when they are long on average.
            int zeros = 0, zeroRuns = 1, others = 0, otherRuns = 1;
            for (int i = 0, next = 0; i < used.Length;)
            {
                int symbol = used[i];
                if (symbol - next >= 3) { zeros += symbol - next; ++zeroRuns; }
                int run = RunLength(depth, used, i);
                if (run >= 4) { others += run; ++otherRuns; }
                i += run;
                next = symbol + run;
            }
            runsOfZero = zeros > zeroRuns * 2;
            runsOfOthers = others > otherRuns * 2;
        }
        int size = 0;
        int previous = Constants.InitialRepeatedCodeLength;
        for (int i = 0, next = 0; i < used.Length;)
        {
            int symbol = used[i];
            int gap = symbol - next;
            if (gap != 0)
            {
                if (gap >= 3 && runsOfZero)
                {
                    if (gap == 11)
                    {
                        lengths[size++] = 0;
                        --gap;
                    }
                    size = AddRepeat(lengths, size, Constants.RepeatZeroCodeLength, 3, gap);
                }
                else
                {
                    lengths.AsSpan(size, gap).Clear();
                    size += gap;
                }
            }
            byte value = depth[symbol];
            int run = runsOfOthers ? RunLength(depth, used, i) : 1;
            i += run;
            next = symbol + run;
            if (previous != value)
            {
                previous = value;
                lengths[size++] = value;
                --run;
            }
            if (run == 7)
            {
                lengths[size++] = value;
                --run;
            }
            if (run < 3)
            {
                for (; run != 0; --run) lengths[size++] = value;
            }
            else
            {
                size = AddRepeat(lengths, size, Constants.RepeatPreviousCodeLength, 2, run);
            }
        }
        return size;
    }

    /// <summary>Number of consecutive symbols from the one at <paramref name="i"/> that share its code length.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RunLength(ReadOnlySpan<byte> depth, ReadOnlySpan<ushort> used, int i)
    {
        int symbol = used[i];
        byte value = depth[symbol];
        int end = symbol + 1;
        while ((uint)end < (uint)depth.Length && depth[end] == value) end++;
        return end - symbol;
    }

    // ---------------------------------------------------------------- storing codes

    private static void StoreCodeLengthCode(int numCodes, byte[] lengthDepths, BitWriter w)
    {
        ReadOnlySpan<byte> storageOrder = Constants.CodeLengthCodeOrder;
        ReadOnlySpan<byte> symbols = Constants.CodeLengthCodeSymbols;
        ReadOnlySpan<byte> widths = Constants.CodeLengthCodeBitLengths;
        int codesToStore = Constants.CodeLengthCodes;
        if (numCodes > 1)
        {
            while (codesToStore > 0 && lengthDepths[storageOrder[codesToStore - 1]] == 0) --codesToStore;
        }
        int skip = 0;
        if (lengthDepths[storageOrder[0]] == 0 && lengthDepths[storageOrder[1]] == 0)
        {
            skip = lengthDepths[storageOrder[2]] == 0 ? 3 : 2;
        }
        ulong bits = (ulong)skip;
        int numBits = 2;
        for (int i = skip; i < codesToStore; ++i)
        {
            int l = lengthDepths[storageOrder[i]];
            bits |= (ulong)symbols[l] << numBits;
            numBits += widths[l];
            if (numBits > 48)
            {
                w.WriteBits(numBits, bits);
                bits = 0;
                numBits = 0;
            }
        }
        w.WriteBits(numBits, bits);
    }

    /// <summary>Stores a complex prefix code given symbol depths for an alphabet of <paramref name="num"/> symbols.</summary>
    public static void StoreHuffmanTree(ReadOnlySpan<byte> depths, int num, BitWriter w)
    {
        Scratch scratch = GetScratch();
        depths = depths.Slice(0, num);
        StoreHuffmanTree(scratch, depths, scratch.Used.AsSpan(0, CollectUsed(depths, scratch.Used)), w);
    }

    private static void StoreHuffmanTree(Scratch scratch, ReadOnlySpan<byte> depths, ReadOnlySpan<ushort> used, BitWriter w)
    {
        ushort[] lengths = scratch.Lengths;
        int size = WriteCodeLengths(depths, used, depths.Length > 50, lengths);
        Span<uint> histogram = stackalloc uint[Constants.CodeLengthCodes];
        histogram.Clear();
        for (int i = 0; i < size; ++i) ++histogram[(byte)lengths[i]];

        byte[] lengthDepths = scratch.LengthDepths;
        uint[] lengthCodes = scratch.LengthCodes;
        ushort[] lengthUsed = scratch.LengthUsed;
        Array.Clear(lengthDepths, 0, lengthDepths.Length);
        int numCodes = CollectUsed(histogram, lengthUsed);
        BuildDepths(scratch, histogram, lengthUsed, numCodes, 5, lengthDepths);
        AssignCodes(lengthDepths, 0, lengthUsed.AsSpan(0, numCodes), lengthCodes);
        StoreCodeLengthCode(numCodes, lengthDepths, w);
        // A lone code-length symbol takes no bits.
        if (numCodes == 1) lengthCodes[lengthUsed[0]] = 0;
        w.WriteCodeLengths(lengths.AsSpan(0, size), lengthCodes);
    }

    private static void StoreSimpleHuffmanTree(ReadOnlySpan<byte> depths, ReadOnlySpan<ushort> used, int maxBits, BitWriter w)
    {
        Span<int> symbols = stackalloc int[4];
        int n = used.Length;
        for (int i = 0; i < n; i++) symbols[i] = used[i];
        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
            {
                if (depths[symbols[j]] < depths[symbols[i]]) (symbols[j], symbols[i]) = (symbols[i], symbols[j]);
            }
        }
        // At most 4 + 4 * 11 + 1 bits.
        ulong bits = 1UL | ((ulong)(n - 1) << 2);
        int numBits = 4;
        for (int i = 0; i < n; i++, numBits += maxBits) bits |= (ulong)symbols[i] << numBits;
        if (n == 4)
        {
            bits |= (depths[symbols[0]] == 1 ? 1UL : 0UL) << numBits;
            ++numBits;
        }
        w.WriteBits(numBits, bits);
    }

    /// <summary>
    /// Builds a prefix code for <paramref name="histogram"/> (the first symbols of an alphabet of
    /// <paramref name="alphabetSize"/>), stores it, and fills <paramref name="codes"/> with (depth &lt;&lt; 16) | bits
    /// per symbol of the histogram: zero for unused symbols and for a lone one, which takes no bits. Returns the bits
    /// the histogram's symbols take with this code, plus <paramref name="extraBits"/> (when not empty) for each.
    /// </summary>
    public static long BuildAndStoreHuffmanTree(ReadOnlySpan<uint> histogram, int alphabetSize, Span<uint> codes, BitWriter w, ReadOnlySpan<byte> extraBits = default)
    {
        Scratch scratch = GetScratch();
        ushort[] usedArray = scratch.Used;
        int count = CollectUsed(histogram, usedArray);
        ReadOnlySpan<ushort> used = usedArray.AsSpan(0, count);
        int maxBits = alphabetSize <= 1 ? 0 : BitOperations.Log2((uint)(alphabetSize - 1)) + 1;
        codes.Slice(0, histogram.Length).Clear();
        if (count <= 1)
        {
            int symbol = count == 0 ? 0 : used[0];
            w.WriteBits(4 + maxBits, 1UL | ((ulong)symbol << 4));
            return count == 0 || extraBits.IsEmpty ? 0 : (long)histogram[symbol] * extraBits[symbol];
        }
        byte[] depth = scratch.Depths;
        Array.Clear(depth, 0, histogram.Length);
        BuildDepths(scratch, histogram, usedArray, count, MaxDepth, depth);
        AssignCodes(depth, 0, used, codes);
        long bits = 0;
        if (extraBits.IsEmpty)
        {
            foreach (ushort symbol in used) bits += (long)histogram[symbol] * depth[symbol];
        }
        else
        {
            foreach (ushort symbol in used) bits += (long)histogram[symbol] * (depth[symbol] + extraBits[symbol]);
        }
        ReadOnlySpan<byte> depths = depth.AsSpan(0, histogram.Length);
        if (count <= 4) StoreSimpleHuffmanTree(depths, used, maxBits, w);
        else StoreHuffmanTree(scratch, depths, used, w);
        return bits;
    }
}
