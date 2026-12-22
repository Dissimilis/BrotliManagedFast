using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET7_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif
#if !NETSTANDARD2_0
using System.Numerics;
#endif

namespace BrotliManagedFast.Internal;

/// <summary>Per-quality tuning knobs for the match finder.</summary>
internal readonly struct QualityParams
{
    public readonly int HashBits;
    public readonly int ChainDepth;
    public readonly bool Lazy;
    public readonly int NiceLength;   // stop searching when a match this long is found
    public readonly int BlockBits;    // metablock size (log2)
    public readonly int HashStep;     // insert every n-th position during skipped copies (1 = all)
    public readonly int BucketBits;   // bucket hasher (qualities 3+): log2 of the number of buckets
    public readonly int SlotBits;     // bucket hasher: log2 of the positions remembered per bucket
    public readonly int Sweep;        // quick hasher (quality 4): neighbouring keys probed (reference BUCKET_SWEEP)
    public readonly bool Zopfli;      // qualities 10-11: binary-tree hasher, shortest-path parse, block splitting and context modeling
    public readonly int ZopfliLen;    // copy length above which only the longest match is considered
    public readonly int ZopfliCandidates;   // command start positions expanded per position
    public readonly int ZopfliPasses; // shortest-path passes (the second uses the first pass's statistics)
    public readonly int ZopfliLastPassCandidates;   // command start positions per position in a third or later final pass
    public readonly int BinarySlotBits;   // bucket hasher: SlotBits for binary data, when shallower (0 = SlotBits)

    public QualityParams(int hashBits, int chainDepth, bool lazy, int niceLength, int blockBits, int hashStep, int bucketBits = 0, int slotBits = 0, int sweep = 0,
        bool zopfli = false, int zopfliLen = 0, int zopfliCandidates = 0, int zopfliPasses = 0, int zopfliLastPassCandidates = 0,
        int binarySlotBits = 0)
    {
        BinarySlotBits = binarySlotBits;
        HashBits = hashBits; ChainDepth = chainDepth; Lazy = lazy; NiceLength = niceLength; BlockBits = blockBits; HashStep = hashStep;
        BucketBits = bucketBits; SlotBits = slotBits; Sweep = sweep;
        Zopfli = zopfli; ZopfliLen = zopfliLen; ZopfliCandidates = zopfliCandidates; ZopfliPasses = zopfliPasses;
        ZopfliLastPassCandidates = zopfliLastPassCandidates != 0 ? zopfliLastPassCandidates : zopfliCandidates;
    }

    public bool UseBuckets => BucketBits != 0;
    /// <summary>Direct-mapped multi-probe table (the reference's H4), used at quality 4.</summary>
    public bool Quick => Sweep != 0;

    // Quality 0: one-pass emission (EncoderCore.OnePass.cs); with a prefix dictionary or a large window it falls
    // back to the greedy parser. Qualities 0-2: single-probe greedy parser (6-byte hash). 3 and 4: H3/H4-style direct-mapped table probed at
    // two or four neighbouring keys (6-byte hash, 17 or 18 bits), lazy matching at 4. 5-9: bucket hasher with
    // 2^SlotBits recent positions per bucket (4-byte hash), the reference's lazy matching, cached-distance matches
    // from two bytes and the static dictionary. Bucket memory is 4 << (BucketBits + SlotBits) bytes. Depths are
    // the reference's (16 to 256 positions); 5 and 6 keep more buckets than its 16384 (65536 and 32768), which
    // measured smaller and no slower.
    public static QualityParams For(int quality) => quality switch
    {
        0 => new QualityParams(16, 1, false, 16, 16, 2),
        1 => new QualityParams(16, 2, false, 24, 17, 1),
        2 => new QualityParams(18, 4, false, 32, 16, 1),
        3 => new QualityParams(17, 8, false, 48, 16, 1, sweep: 2),
        4 => new QualityParams(18, 16, true, 64, 16, 1, sweep: 4),
        5 => new QualityParams(17, 32, true, 96, 16, 1, 16, 4),
        6 => new QualityParams(18, 48, true, 128, 16, 1, 15, 5),
        // From 7 the metablocks are split into blocks of their own statistics, up to 13 literal codes each, and a long
        // metablock shares those codes between more data: 2 MB ones were 0.1 to 1.5 percent smaller than 256 KB on
        // inputs over 1 MB and up to a quarter faster. The reference goes to 8 MB; 4 MB gained another 0.2 percent.
        7 => new QualityParams(18, 64, true, 192, 21, 1, 15, 6),
        // Binary data at 8 walks 64 slots, not 128: they bought a DLL 0.16 percent and a map tile nothing, for 1.7
        // times the encode time. Text keeps the depth, which is where its ratio comes from.
        8 => new QualityParams(18, 128, true, 256, 21, 1, 15, 7, binarySlotBits: 6),
        9 => new QualityParams(18, 256, true, 512, 21, 1, 15, 8),
        // Qualities 10 and 11 run the shortest-path parser over a binary-tree hasher and split the metablock
        // into blocks with per-context histograms; 10 expands one command start per position and takes the
        // longest match above 150 bytes, 11 expands five and runs two more passes over the previous pass's statistics.
        10 => new QualityParams(17, 0, false, 0, 22, 1, zopfli: true, zopfliLen: 150, zopfliCandidates: 1, zopfliPasses: 1),
        // The third pass expands two starts instead of five: it keeps two thirds of that pass's gain (0.17 against
        // 0.26 percent below native over seven files) for about half its time.
        _ => new QualityParams(17, 0, false, 0, 22, 1, zopfli: true, zopfliLen: 325, zopfliCandidates: 5, zopfliPasses: 3, zopfliLastPassCandidates: 2),
    };
}

/// <summary>Whether the greedy parser probes the last distance before its table, as a type argument.</summary>
internal interface IGreedyMode
{
    bool ProbeLast { get; }
}

internal struct GreedyPlain : IGreedyMode
{
    public bool ProbeLast => false;
}

internal struct GreedyProbeLast : IGreedyMode
{
    public bool ProbeLast => true;
}

/// <summary>
/// The bucket hasher's key, as a type argument: five bytes, or four with or without slot tags (the slots per bucket
/// when tagged, so the tag compare is unrolled for the width).
/// </summary>
internal interface IBucketHash
{
    bool FiveBytes { get; }
    int TagSlots { get; }
    bool SvePrefetch { get; }
}

internal struct BucketHash4 : IBucketHash
{
    public bool FiveBytes => false;
    public int TagSlots => 0;
    public bool SvePrefetch => false;
}

internal struct BucketHash4Tag16 : IBucketHash
{
    public bool FiveBytes => false;
    public int TagSlots => 16;
    public bool SvePrefetch => false;
}

internal struct BucketHash4Tag32 : IBucketHash
{
    public bool FiveBytes => false;
    public int TagSlots => 32;
    public bool SvePrefetch => false;
}

internal struct BucketHash4Tag64 : IBucketHash
{
    public bool FiveBytes => false;
    public int TagSlots => 64;
    public bool SvePrefetch => false;
}

internal struct BucketHash5 : IBucketHash
{
    public bool FiveBytes => true;
    public int TagSlots => 0;
    public bool SvePrefetch => false;
}

/// <summary>
/// Key type <typeparamref name="T"/> prefetching each bucket (and its tags) with SVE's PRFB, for Arm cores with SVE:
/// Graviton4's 2 MB second-level cache holds none of the bucket tables whole. A type of its own, so the other
/// instantiations never contain the prefetch: added to them, it cost a map tile 3 percent.
/// </summary>
internal struct SvePrefetching<T> : IBucketHash where T : struct, IBucketHash
{
    public bool FiveBytes => default(T).FiveBytes;
    public int TagSlots => default(T).TagSlots;
    public bool SvePrefetch => true;
}

/// <summary>Keys the quick parser probes per search, as a type argument so the count is a JIT constant.</summary>
internal interface IQuickSweep
{
    int Count { get; }
}

internal struct Sweep2 : IQuickSweep
{
    public int Count => 2;
}

internal struct Sweep4 : IQuickSweep
{
    public int Count => 4;
}

/// <summary>One insert-and-copy command produced by the match finder, with its prefix codes precomputed.</summary>
internal struct Command
{
    public int InsertLength;
    /// <summary>Copy length in the low 25 bits; for static-dictionary references the high 7 bits hold (length code - length) in two's complement.</summary>
    public int CopyLength;
    /// <summary>Insert-and-copy command symbol (0..703).</summary>
    public ushort CmdPrefix;
    /// <summary>Distance symbol in the low 10 bits, number of extra bits in the high bits.</summary>
    public ushort DistPrefix;
    /// <summary>Distance extra bits.</summary>
    public uint DistExtra;

    /// <summary>Bytes the command copies.</summary>
    public int CopyLen => CopyLength & 0x1FFFFFF;

    /// <summary>The copy length the length code describes (differs from <see cref="CopyLen"/> only for dictionary words).</summary>
    public int CopyLenCode
    {
        get
        {
            int modifier = (int)((uint)CopyLength >> 25);
            int delta = (sbyte)(byte)(modifier | ((modifier & 0x40) << 1));
            return (CopyLength & 0x1FFFFFF) + delta;
        }
    }
}

/// <summary>
/// Streaming RFC 7932 encoder: accumulates input in a sliding buffer, finds matches with hash chains,
/// and emits one metablock per block (or per flush) with one prefix code per alphabet.
/// </summary>
internal sealed partial class EncoderCore : IDisposable, IZopfliSink
{

    private const int MinMatch = 4;
    /// <summary>Bytes hashed by the greedy parser (the reference's fast paths hash 5 or 6); the tag check stays 4 bytes.</summary>
    private const int GreedyHashBytes = 6;
    private const ulong GreedyHashMul = 0x1FE35A7BD3579BD3UL; // reference kHashMul64
    /// <summary>
    /// Positions inserted per match at quality 1: the first four. Eight were 0.9 percent smaller over seven files but
    /// left text 7 to 9 percent slower, and slower than native; with four every text file stays below native's size.
    /// </summary>
    private const int InsertLimit = 4;
    /// <summary>Quality 2 has time to spare against native: twice the positions per match (and a 2^18 table).</summary>
    private const int InsertLimitQuality2 = 16;
    private const int MaxCopyLength = (1 << 24) + 2117; // largest copy length code range (see RFC 7932 5)

    private readonly QualityParams _q;
    private int _windowBits;
    private readonly bool _largeWindow;
    private readonly long _maxCodableDistance;
    private readonly int _blockSize;
    private int _maxBackward;
    private readonly bool _concatenable;
    /// <summary>What precedes this encoder's output has distances in the decoder's cache that are not known here.</summary>
    private readonly bool _coldDistances;
    /// <summary>Stream bytes before virtual position 0: static-dictionary distances depend on the position in the stream.</summary>
    private readonly long _streamOffset;
    private readonly ArrayPool<byte> _pool;

    // Sliding input buffer: bytes [_dictLength .. ) are stream data; a prefix dictionary occupies [0, _dictLength).
    private byte[] _buf;
    private int _bufLen;          // bytes currently in _buf (including dictionary prefix)
    private long _bufBase;        // virtual position of _buf[0] (dictionary starts at -dictLength)
    private int _dictLength;
    private long _streamPos;      // virtual position of the next byte to be processed (start of pending block)
    private long _inputEnd;       // virtual position of the end of buffered input
    private long _matchStart;     // virtual position from which matches may be searched (window / fragment start)

    // Qualities 0-2: one head entry per hash. Qualities 3+: buckets of recent positions.
    private int[] _head;
    private int _hashShift;
    private int[] _buckets;
    private ushort[] _bucketNum;
    /// <summary>
    /// Eight more hash bits per bucket slot, beside <see cref="_buckets"/>, for four-byte keys in buckets of up to 64
    /// slots (the reference's h58 shape): a slot whose tag differs cannot hold the same four bytes, so the search
    /// compares a bucket's tags at once and visits only the slots that agree. Empty otherwise.
    /// </summary>
    private byte[] _tags = Array.Empty<byte>();
    // Offset of the first tag in _tags that starts a cache line, so a bucket's tags never straddle two.
    private int _tagBase;
    private int _slotBits;
    private int _slotMask;
    // Prefix dictionary positions get their own tables so stream positions cannot evict them:
    // a head table for the greedy parser and buckets for the bucket hasher.
    private int[] _dictHead;
    private int[] _dictBuckets;
    private ushort[] _dictBucketNum;
    // Bucket hasher key length, chosen from the first metablock (ChooseBucketHash).
    private bool _bucketHashChosen;
    private bool _bucketHashFive;
    private bool _tableWidthChosen;

    private readonly int[] _distCache = { 4, 11, 15, 16 };
    /// <summary>
    /// The distances the bucket parser tries before searching the hash buckets. A match at one of these costs a
    /// short distance code of a few bits instead of a full one, which is worth more than a slightly longer match
    /// found elsewhere. Sized by <see cref="_numDistCandidates"/>; the reference's PrepareDistanceCache fills the
    /// entries past the fourth with the neighbours of the first two.
    /// </summary>
    private readonly int[] _distCandidates = new int[16];
    private int _numDistCandidates;
    private bool _prefetchBuckets;
    private int _hashBits;
    private bool _prepared;
    /// <summary>Largest size the input buffer needs: the window and two blocks. It grows up to it with the input.</summary>
    private long _bufCapacity;
    /// <summary>Never shrink the quick table below this: collisions cost more than the fill saves.</summary>
    private const int MinQuickHashBits = 10;
    private int _distPushed;
    /// <summary>Static-dictionary probes in the bucket parser, with the reference's give-up rule (fewer than one hit per 128 lookups).</summary>
    private readonly bool _staticDictionary;
    private long _dictNumLookups;
    private long _dictNumMatches;
    private readonly ushort[] _sdWords = Array.Empty<ushort>();
    private readonly byte[] _sdLengths = Array.Empty<byte>();

    private readonly int _quality;
    private long _sizeHint;

    // Quality 11
    private ZopfliParser? _zopfli;
    private readonly MetaBlockSplit? _mb;
    private readonly MetaBlockSplit? _greedyMb;

    private Command[] _commands;
    private int _numCommands;

    private BitWriter _writer = null!;   // from Prepare
    private uint _pendingByte;
    private int _pendingBits;
    private bool _headerWritten;
    private bool _finished;

    // Output drain
    private byte[]? _out;
    private int _outPos;
    private int _outLen;

    /// <summary>
    /// The symbol tables of one encoder, about 20 KB. A thread keeps one idle set, since a one-shot call builds a whole
    /// encoder and on a small payload acquiring them was much of the operation. A reused set holds old data: the
    /// histograms are cleared per block and every code table is filled before it is read.
    /// </summary>
    private sealed class SymbolTables
    {
        public readonly uint[] LiteralHistogram = new uint[Constants.NumLiteralSymbols];
        public readonly uint[] LiteralHistogram4 = new uint[4 * Constants.NumLiteralSymbols];   // four stripes, merged per block
        public readonly uint[] CommandHistogram = new uint[Constants.NumCommandSymbols];
        public readonly uint[] DistanceHistogram = new uint[Constants.DistanceAlphabetSize(0, 0, Constants.LargeMaxDistanceBits)];
        // (depth << 16) | bits
        public readonly uint[] LiteralCodes = new uint[Constants.NumLiteralSymbols];
        public readonly uint[] CommandCodes = new uint[Constants.NumCommandSymbols];
        public readonly uint[] DistanceCodes = new uint[Constants.DistanceAlphabetSize(0, 0, Constants.LargeMaxDistanceBits)];

        [ThreadStatic]
        private static SymbolTables? t_idle;

        public static SymbolTables Rent()
        {
            SymbolTables? tables = t_idle;
            t_idle = null;
            return tables ?? new SymbolTables();
        }

        public static void Return(SymbolTables tables) => t_idle = tables;
    }

    private SymbolTables? _symbols;
    private readonly uint[] _litHisto4 = Array.Empty<uint>();
    private readonly uint[] _cmdHisto = Array.Empty<uint>();
    private readonly uint[] _distHisto = Array.Empty<uint>();

    // Extra bits per command symbol and per distance symbol, for sizing a metablock from its histograms.
    private static readonly byte[] CommandExtraBits = BuildCommandExtraBits();
    private static readonly byte[] DistanceExtraBits = BuildDistanceExtraBits();

    private static byte[] BuildCommandExtraBits()
    {
        var bits = new byte[Constants.NumCommandSymbols];
        for (int i = 0; i < bits.Length; i++) bits[i] = (byte)(CommandLut.Table[i].InsertExtraBits + CommandLut.Table[i].CopyExtraBits);
        return bits;
    }

    private static byte[] BuildDistanceExtraBits()
    {
        var bits = new byte[Constants.DistanceAlphabetSize(0, 0, Constants.LargeMaxDistanceBits)];
        for (int i = Constants.NumDistanceShortCodes; i < bits.Length; i++) bits[i] = (byte)(((i - Constants.NumDistanceShortCodes) >> 1) + 1);
        return bits;
    }

    /// <param name="options">Read here only; later changes to it have no effect.</param>
    /// <param name="inputSize">The size of the input when the caller has all of it; the options' own hint wins.</param>
    /// <param name="streamOffset">For one part of a stream whose parts are compressed separately, the bytes before it;
    /// -1 for a whole stream. A part keeps the options' window, and only the first writes the header.</param>
    /// <param name="history">The end of those bytes, which the part may refer to.</param>
    public EncoderCore(BrotliCompressionOptions options, long inputSize = 0, long streamOffset = -1, ReadOnlySpan<byte> history = default)
    {
        // Several pooled buffers are acquired below. If any acquisition fails, hand back the ones
        // already taken: the caller never receives the instance, so nothing else can dispose it.
        try
        {
            options.Validate();
            _q = QualityParams.For(options.Quality);
            _quality = options.Quality;
            // Only the four cached distances, and only from quality 5. The reference also tries each one give or
            // take 1, 2 and 3 at the higher qualities, measured here as a further 100 bytes on the corpus and 692 on
            // a JSON sample for about half as much encode time again. Qualities 3 and 4 run the quick parser, which
            // probes the last distance only, as the reference's H3 and H4 do.
            _numDistCandidates = _q.UseBuckets && options.Quality >= 5 ? 4 : 0;
            // Prefetch the bucket line only where the table is far larger than cache and the walk
            // is long enough to hide the miss. Measured: quality 9 gains 3-18 percent, most of it
            // on binary data, while quality 4 gains nothing because its table is cache-resident,
            // so the extra instruction is a small loss there.
            _prefetchBuckets = _q.UseBuckets && options.Quality >= 5;
            PrepareDistanceCandidates();
            _sizeHint = options.SizeHint > 0 ? options.SizeHint : inputSize + history.Length;
            _largeWindow = options.LargeWindow && options.WindowLog > Constants.MaxWindowBits;
            int wbits = options.WindowLog;
            if (_sizeHint > 0 && !_largeWindow && !options.Concatenable && streamOffset < 0)
            {
                wbits = WindowBitsFor(_sizeHint, wbits);
            }
            _windowBits = wbits;
            _dictLength = options.Dictionary?.Length ?? 0;
            // Quality 0 compresses in one pass, emitting while it parses. A prefix dictionary or a large window
            // falls back to the two-pass greedy parser, which handles both.
            if (options.Quality == 0 && _dictLength == 0 && !_largeWindow) _onePass = OnePassState.Rent();
            // One pass needs no command buffer, so its blocks are as large as its longest metablock.
            int blockBits = Math.Min(_onePass != null ? 20 : _q.BlockBits, Math.Max(Constants.MinWindowBits, _windowBits));
            _blockSize = 1 << blockBits;
            _maxBackward = (int)Math.Min((1L << _windowBits) - Constants.WindowGap, int.MaxValue / 2);
            // Largest distance the distance alphabet can express with these parameters. Ordinary matches are
            // bounded by the window and stay well under it, but a prefix dictionary sits beyond the window, so a
            // long one can reach distances that have no symbol.
            _maxCodableDistance = DistanceParams.Create(0, 0, _largeWindow).MaxDistance;
            _concatenable = options.Concatenable;
            _pool = options.Pool ?? ArrayPool<byte>.Shared;
            // A concatenable fragment cannot know its position in the joined stream, which dictionary distances depend on.
            _coldDistances = _concatenable || streamOffset > 0;
            _streamOffset = Math.Max(0, streamOffset - history.Length);
            _headerWritten = streamOffset > 0;
            _staticDictionary = _q.UseBuckets && !_concatenable;
            if (_staticDictionary)
            {
                _sdWords = StaticDictionaryHash.Words;
                _sdLengths = StaticDictionaryHash.Lengths;
            }
            // The input buffer starts small and grows with the input, so a short stream of unknown size does not hold
            // a whole window.
            long windowBytes = Math.Min(1L << _windowBits, 1L << 24);
            _bufCapacity = Math.Min(_dictLength + windowBytes + _blockSize * 2L + 64, int.MaxValue - 64);
            _buf = _pool.Rent((int)Math.Min(_bufCapacity, _dictLength + Math.Max(InitialBufferSize, _sizeHint + BufferSlack)));
            if (_dictLength > 0)
            {
                options.Dictionary!.Span.CopyTo(_buf);
            }
            history.CopyTo(_buf.AsSpan(_dictLength));
            _bufLen = _dictLength + history.Length;
            _bufBase = -_dictLength;
            _streamPos = history.Length;
            _inputEnd = history.Length;
            _matchStart = -_dictLength;

            _head = Array.Empty<int>();
            _buckets = Array.Empty<int>();
            _bucketNum = Array.Empty<ushort>();
            _dictHead = Array.Empty<int>();
            _dictBuckets = Array.Empty<int>();
            _dictBucketNum = Array.Empty<ushort>();
            _commands = Array.Empty<Command>();
            if (_onePass == null)
            {
                _symbols = SymbolTables.Rent();
                _litHisto4 = _symbols.LiteralHistogram4;
                _cmdHisto = _symbols.CommandHistogram;
                _distHisto = _symbols.DistanceHistogram;
            }
            if (_q.Zopfli)
            {
                _mb = new MetaBlockSplit();
            }
            else if (options.Quality >= 7)
            {
                // One-pass block splitting, at the dense end of the fast tier only. It buys 0.2 to 1.6 percent at
                // every quality but costs 13 to 87 percent of the encode time, which is worth paying only where
                // there is time to spare: from quality 7 the deeper buckets leave room for it, while quality 4,
                // the default, is at parity with native's time and ahead of it on ratio.
                _greedyMb = new MetaBlockSplit();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Bytes the buffer keeps free past its data, so a whole word can be read at any position in it.</summary>
    private const int BufferSlack = 8;

    /// <summary>Enough for a small payload; the buffer doubles from here.</summary>
    private const int InitialBufferSize = 1 << 16;

    /// <summary>
    /// The smallest window, at most <paramref name="limit"/>, that covers <paramref name="size"/> bytes. It starts at
    /// 16 bits, whose header takes one bit where the smaller windows' take seven.
    /// </summary>
    internal static int WindowBitsFor(long size, int limit)
    {
        int needed = Math.Min(16, limit);
        while (needed < limit && (1L << needed) - Constants.WindowGap < size) needed++;
        return needed;
    }

    /// <summary>
    /// Acquires the match-finding tables, when the first block is about to be emitted. If that block is also the last,
    /// the input's exact size is known by now, whether or not it was announced, and the window and the tables are
    /// sized to it: filling a full table would be nearly all of a small encode.
    /// </summary>
    private void Prepare(bool isLast)
    {
        int blockLength = (int)(_inputEnd - _streamPos);
        if (isLast)
        {
            // An announced size has set the window already, and an announcement larger than the input keeps it larger.
            if (_sizeHint <= 0 && _inputEnd > 0 && !_largeWindow && !_concatenable)
            {
                _windowBits = WindowBitsFor(_inputEnd, _windowBits);
                _maxBackward = (int)((1L << _windowBits) - Constants.WindowGap);
            }
            _sizeHint = _inputEnd;
        }
        long size = _sizeHint;
        // The pool hands back dirty memory, which the writer tolerates: every store zeroes the bytes ahead of it.
        _writer = new BitWriter(_pool, OutputBound(blockLength));
        if (isLast && blockLength == 0) return;
        if (_q.UseBuckets)
        {
            _hashShift = 32 - _q.BucketBits;
            _slotBits = _q.SlotBits;
            _slotMask = (1 << _q.SlotBits) - 1;
            _buckets = ArrayPool<int>.Shared.Rent(1 << (_q.BucketBits + _q.SlotBits));   // contents never read past _bucketNum
            _bucketNum = ArrayPool<ushort>.Shared.Rent(1 << _q.BucketBits);
            Array.Clear(_bucketNum, 0, 1 << _q.BucketBits);
        }
        else
        {
            // A table wider than the input is pure setup cost: the fill is the whole of a small
            // encode. Shrink it to the announced size, and keep the full geometry from the
            // threshold up so corpus output stays byte-identical.
            _hashBits = _q.HashBits;
            // The dictionary's positions go into this table too, so a small payload with a
            // large prefix dictionary still needs the full geometry. Sizing on the payload
            // alone cost 17 bytes against 133 on a 200-byte payload quoting a 64 KB dictionary.
            long hint = size > 0 ? size + _dictLength : 0;
            if (hint > 0 && hint < (1L << _q.HashBits))
            {
                int need = BitOperations.Log2((uint)Math.Max(hint, 1)) + 1;
                _hashBits = Math.Max(MinQuickHashBits, Math.Min(_q.HashBits, need + 1));
            }
            _hashShift = 32 - _hashBits;
            // Rented (not zeroed) and filled once; a fresh array would be zeroed and then filled.
            _head = ArrayPool<int>.Shared.Rent(1 << _hashBits);
            // The one-pass parser reads candidates without a validity test, so its table starts at position
            // zero, a readable byte, as the reference's does; the other parsers test for int.MinValue.
            _head.AsSpan(0, 1 << _hashBits).Fill(_onePass != null ? 0 : int.MinValue);
        }
        if (_q.Zopfli)
        {
            // The match tree covers the window, or the announced input when that is smaller (a concatenable
            // fragment keeps the window of the whole stream but only ever matches inside itself).
            int treeBits = _windowBits;
            if (size > 0)
            {
                long positions = size + _dictLength;
                int hintBits = Constants.MinWindowBits;
                while (hintBits < treeBits && (1L << hintBits) < positions) hintBits++;
                treeBits = hintBits;
            }
            _zopfli = new ZopfliParser(treeBits, Constants.DistanceAlphabetSize(0, 0, _largeWindow ? Constants.LargeMaxDistanceBits : Constants.MaxDistanceBits),
                DistanceParams.Create(0, 0, _largeWindow).MaxDistance, _q.ZopfliLen, _q.ZopfliCandidates, _q.ZopfliPasses, _q.ZopfliLastPassCandidates,
                // The direct scan for short matches looks 64 positions back at quality 11 and 16 below, as the
                // reference's does; 64 at quality 10 cost 3 percent and 550 bytes on seven files.
                _quality >= 11 ? 64 : 16);
        }
        // Make the prefix dictionary findable: the most recent dictionary position per hash.
        if (_dictLength >= MinMatch)
        {
            // Only the tail of the dictionary is reachable: a match there is coded as a backward distance, and
            // distances above what the alphabet can express have no symbol. A longer dictionary keeps working,
            // its unreachable head simply never matches, which is what the reference does by keeping only the
            // last window's worth.
            long firstIndexable = FirstIndexableDictionaryPosition();
            // The bucket hasher's tables wait for its key length, which the first metablock decides.
            if (!_q.UseBuckets)
            {
                _dictHead = new int[1 << _hashBits];
                for (int k = 0; k < _dictHead.Length; k++) _dictHead[k] = int.MinValue;
                ref byte dictRef = ref MemoryMarshal.GetReference(_buf.AsSpan());
                int shift64 = 64 - _hashBits;
                for (long p = firstIndexable; p <= -MinMatch; p++)
                {
                    ulong w = WordAt(ref dictRef, Index(p), _dictLength);
                    _dictHead[_q.Quick ? HashQuick(w, shift64) : HashGreedy(w, shift64)] = (int)p;
                }
            }
        }
    }

    private bool _historyIndexed;

    /// <summary>Makes the bytes before the first block findable, for a part of a stream that starts with some.</summary>
    private void IndexHistory()
    {
        _historyIndexed = true;
        long end = _streamPos;
        // Only positions whose whole key is there, which matters when a tiny last block follows.
        end = Math.Min(end, _inputEnd - 7);
        if (_q.Zopfli)
        {
            // The last 127 positions belong to StitchHasher.
            BinaryTreeHasher hasher = _zopfli!.Hasher;
            for (long p = 0; p <= _streamPos - BinaryTreeHasher.MaxTreeCompLength; p++) hasher.Store(_buf, _bufBase, p, Math.Min(_maxBackward, p));
        }
        else if (_q.UseBuckets)
        {
            if (_bucketHashFive) InsertRange<BucketHash5>(0, end);
            else if (_tags.Length == 0) InsertRange<BucketHash4>(0, end);
            else InsertRange<BucketHash4Tag16>(0, end);   // the same whatever the slot count
        }
        else
        {
            ref byte buf = ref MemoryMarshal.GetReference(_buf.AsSpan());
            ref int head = ref MemoryMarshal.GetReference(_head.AsSpan());
            int shift64 = 64 - _hashBits;
            int mask = (1 << _hashBits) - 1;
            int wiggle = _q.Quick ? (_q.Sweep - 1) << 3 : 0;
            for (int i = 0; i < (int)end; i++)
            {
                ulong w = Read64(ref buf, i);
                int key = _q.Quick ? (HashQuick(w, shift64) + (i & wiggle)) & mask : HashGreedy(w, shift64);
                Unsafe.Add(ref head, (nuint)(uint)key) = i;
            }
        }
    }

    /// <summary>Enough for a compressed block, so that its storage does not grow while it is written.</summary>
    private static int OutputBound(int blockLength) => blockLength + (blockLength >> 2) + 1024;

    private long FirstIndexableDictionaryPosition() => -Math.Min(_dictLength, Math.Max(0, _maxCodableDistance - _maxBackward));

    /// <summary>
    /// Picks the bucket hasher's key length from the first metablock, then indexes the prefix dictionary with it.
    /// Five bytes for text, where four-byte keys such as " the" fill the buckets with short matches and push the
    /// longer ones out; four for binary data, whose short matches a five-byte key misses. On seven files five bytes
    /// made text 0.3 to 2.5 percent smaller at quality 5 and binary data 0.5 to 0.8 percent larger.
    /// </summary>
    private void ChooseBucketHash(long start, int length)
    {
        _bucketHashChosen = true;
        _bucketHashFive = LooksLikeText(_buf, Index(start), length);
        if (!_bucketHashFive && _q.BinarySlotBits != 0)
        {
            _slotBits = _q.BinarySlotBits;
            _slotMask = (1 << _slotBits) - 1;
        }
        // Binary data fills its buckets with candidates that share only the bucket: 22 to 28 percent of a DLL's are
        // true four-byte matches, where tags cut the walk to a third. They pay only once the buckets are crowded, so
        // only for inputs of at least 16 positions per bucket (or of unknown size): a 286 KB map tile, 60 percent
        // true, lost 5 to 16 percent with them.
        if (!_bucketHashFive && _slotBits <= 6 && TagsAccelerated && (_sizeHint <= 0 || _sizeHint >= 16L << _q.BucketBits))
        {
            _tags = ArrayPool<byte>.Shared.Rent((1 << (_q.BucketBits + _slotBits)) + 64);
            _tagBase = AlignmentOffset(_tags);
        }
        if (_dictLength < MinMatch) return;
        _dictBuckets = new int[_buckets.Length];
        _dictBucketNum = new ushort[1 << _q.BucketBits];
        // Only positions whose whole key lies inside the dictionary.
        int keyLength = _bucketHashFive ? 5 : MinMatch;
        for (long p = FirstIndexableDictionaryPosition(); p <= -keyLength; p++)
        {
            int h = (int)((_bucketHashFive ? BucketKey<BucketHash5>(Index(p)) : BucketKey<BucketHash4>(Index(p))) >> _hashShift);
            ushort n = _dictBucketNum[h];
            _dictBuckets[(h << _slotBits) + (n & _slotMask)] = (int)p;
            _dictBucketNum[h] = (ushort)(n + 1);
        }
    }

    /// <summary>
    /// Halves the hash table of qualities 0, 1, 3 and 4 for binary data, decided on the first metablock. Text keeps
    /// the whole table: its matches reach far back and a smaller one cost it 0.6 to 1.7 percent. Binary data loses a
    /// tenth of that and runs from a table half the size, which made a 1 MB DLL a fifth faster at quality 4 and a map
    /// tile a tenth faster at quality 1. A table already sized down to a small input, or holding a prefix
    /// dictionary's positions, stays as it is.
    /// </summary>
    private void ChooseTableWidth(long start, int length)
    {
        _tableWidthChosen = true;
        if (_hashBits != _q.HashBits || _dictHead.Length != 0 || LooksLikeText(_buf, Index(start), length)) return;
        _hashBits--;
    }

    /// <summary>
    /// Whether mostly UTF-8, judged on up to eight 512-byte slices spread over the range. Plain ASCII settles it
    /// without parsing: those bytes alone are more UTF-8 than the threshold asks for.
    /// </summary>
    private static bool LooksLikeText(byte[] buf, int start, int length)
    {
        const int Slice = 512;
        int slices = length <= 8 * Slice ? 1 : 8;
        int sliceLength = slices == 1 ? length : Slice;
        int stride = slices == 1 ? 0 : (length - Slice) / 7;
        double threshold = 0.75 * slices * sliceLength;
        long ascii = 0;
        for (int k = 0; k < slices; k++) ascii += AsciiBytes(buf, start + k * stride, sliceLength);
        if (ascii > threshold) return true;
        long utf8 = 0;
        for (int k = 0; k < slices; k++) utf8 += ZopfliParser.Utf8Bytes(buf, start + k * stride, sliceLength);
        return utf8 > threshold;
    }

    /// <summary>Bytes from 1 to 127 in the range, eight at a time.</summary>
    private static int AsciiBytes(byte[] buf, int start, int length)
    {
        ref byte p = ref Unsafe.Add(ref MemoryMarshal.GetReference(buf.AsSpan()), start);
        int count = 0;
        int i = 0;
        for (; i + 8 <= length; i += 8)
        {
            ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i));
            // Bit 7 of each byte: set when the byte is below 128 and, adding 127 to its low bits, not zero.
            ulong t = ((w & 0x7F7F7F7F7F7F7F7FUL) + 0x7F7F7F7F7F7F7F7FUL) & ~w & 0x8080808080808080UL;
            count += (int)(((t >> 7) * 0x0101010101010101UL) >> 56);
        }
        for (; i < length; i++) count += (uint)(Unsafe.Add(ref p, i) - 1) < 0x7F ? 1 : 0;
        return count;
    }

    public int WindowBits => _windowBits;
    internal string DebugState => $"bufBase={_bufBase} bufLen={_bufLen} cap={_buf.Length} streamPos={_streamPos} inputEnd={_inputEnd} block={_blockSize} maxBackward={_maxBackward} dict={_dictLength}";
    public bool IsFinished => _finished && _outLen == 0;

    public void Dispose()
    {
        // This also runs from the constructor when an allocation fails part way, so every field here has to be
        // treated as possibly unset.
        _zopfli?.ReleaseBuffers();
        if (_onePass != null)
        {
            OnePassState.Return(_onePass);
            _onePass = null;
        }
        if (_buf is { Length: not 0 })
        {
            (_pool ?? ArrayPool<byte>.Shared).Return(_buf);
            _buf = Array.Empty<byte>();
        }
        if (_commands is { Length: not 0 })
        {
            ArrayPool<Command>.Shared.Return(_commands);
            _commands = Array.Empty<Command>();
        }
        if (_symbols != null)
        {
            // Hand the symbol tables back exactly once; Dispose can be called more than once.
            SymbolTables.Return(_symbols);
            _symbols = null;
        }
        if (_tags is { Length: not 0 })
        {
            ArrayPool<byte>.Shared.Return(_tags);
            _tags = Array.Empty<byte>();
        }
        if (_buckets is { Length: not 0 })
        {
            ArrayPool<int>.Shared.Return(_buckets);
            _buckets = Array.Empty<int>();
        }
        if (_bucketNum is { Length: not 0 })
        {
            ArrayPool<ushort>.Shared.Return(_bucketNum);
            _bucketNum = Array.Empty<ushort>();
        }
        if (_head is { Length: not 0 })
        {
            ArrayPool<int>.Shared.Return(_head);
            _head = Array.Empty<int>();
        }
        _writer?.Dispose();
    }

    // ------------------------------------------------------------------ public streaming API

    /// <summary>
    /// Consumes input and produces output. Returns Done when finished and drained, DestinationTooSmall when
    /// output remains, NeedMoreData when all input was consumed and more may follow.
    /// </summary>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock)
    {
        bytesConsumed = 0;
        bytesWritten = 0;
        if (_finished)
        {
            bytesWritten = Drain(destination);
            return _outLen == 0 ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
        }
        for (;;)
        {
            if (_outLen != 0)
            {
                bytesWritten += Drain(destination.Slice(bytesWritten));
                if (_outLen != 0) return OperationStatus.DestinationTooSmall;
            }
            // Take input until a block is full.
            int pending = (int)(_inputEnd - _streamPos);
            int room = _blockSize - pending;
            if (room > 0 && bytesConsumed < source.Length)
            {
                int take = Math.Min(room, source.Length - bytesConsumed);
                Append(source.Slice(bytesConsumed, take));
                bytesConsumed += take;
                pending += take;
            }
            bool sourceDone = bytesConsumed == source.Length;
            if (pending >= _blockSize)
            {
                EmitBlock(isLast: false, flush: false);
                continue;
            }
            if (!sourceDone) continue;
            if (isFinalBlock)
            {
                EmitBlock(isLast: true, flush: false);
                _finished = true;
                bytesWritten += Drain(destination.Slice(bytesWritten));
                return _outLen == 0 ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
            }
            return OperationStatus.NeedMoreData;
        }
    }

    /// <summary>Emits all buffered input as a metablock plus byte-alignment so the decoder can output everything so far.</summary>
    public OperationStatus Flush(Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (_finished)
        {
            bytesWritten = Drain(destination);
            return _outLen == 0 ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
        }
        if (_outLen != 0)
        {
            bytesWritten = Drain(destination);
            if (_outLen != 0) return OperationStatus.DestinationTooSmall;
        }
        EmitBlock(isLast: false, flush: true);
        bytesWritten += Drain(destination.Slice(bytesWritten));
        return _outLen == 0 ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
    }

    private int Drain(Span<byte> destination)
    {
        if (_outLen == 0) return 0;
        int n = Math.Min(_outLen, destination.Length);
        _out.AsSpan(_outPos, n).CopyTo(destination);
        _outPos += n;
        _outLen -= n;
        return n;
    }

    // ------------------------------------------------------------------ input buffer

    private void Append(ReadOnlySpan<byte> data)
    {
        if (_bufLen + data.Length + BufferSlack > _buf.Length)
        {
            Slide(data.Length);
        }
        data.CopyTo(_buf.AsSpan(_bufLen));
        _bufLen += data.Length;
        _inputEnd += data.Length;
    }

    /// <summary>Drops bytes older than the window from the front of the buffer (the dictionary prefix goes with them).</summary>
    private void Slide(int incoming)
    {
        if (_buf.Length < _bufCapacity)
        {
            GrowBuffer(_bufLen + incoming);
            return;
        }
        long keepFrom = Math.Max(_bufBase, _streamPos - _maxBackward);
        int drop = (int)(keepFrom - _bufBase);
        if (drop <= 0)
        {
            GrowBuffer(_bufLen + incoming);
            return;
        }
        int remaining = _bufLen - drop;
        Buffer.BlockCopy(_buf, drop, _buf, 0, remaining);
        _bufLen = remaining;
        _bufBase += drop;
        if (_bufBase >= 0 && _dictHead.Length + _dictBuckets.Length != 0)
        {
            // The dictionary prefix has left the buffer: forget its tables. Their negative positions could
            // otherwise wrap to positive indexes once the base passes 2 GiB.
            _dictHead = Array.Empty<int>();
            _dictBuckets = Array.Empty<int>();
            _dictBucketNum = Array.Empty<ushort>();
        }
        // Positions are stored as int. Rebase every virtual position to the buffer start before the base can
        // approach 2^31 (so stores never truncate), and clear head entries that now point below the buffer:
        // the parsers read live head entries without further checks.
        long shift = _bufBase >= 1L << 30 ? _bufBase : 0;
        if (_head.Length != 0)
        {
            int n = 1 << _hashBits;
            for (int i = 0; i < n; i++)
            {
                long e = _head[i];
                if (_onePass != null)
                {
                    // Buffer indexes: move with the buffer, and clamp rather than clear so every entry stays a
                    // readable position.
                    _head[i] = (int)Math.Max(e - drop, 0);
                }
                else if (!_q.Quick)
                {
                    // The greedy parser's table holds buffer indexes: they move with the buffer.
                    _head[i] = e == int.MinValue || e < drop ? int.MinValue : (int)(e - drop);
                }
                else
                {
                    _head[i] = e == int.MinValue || e < _bufBase ? int.MinValue : (int)(e - shift);
                }
            }
        }
        if (shift != 0)
        {
            _zopfli?.Hasher.Reset();
            if (_buckets.Length != 0)
            {
                int n = 1 << (_q.BucketBits + _q.SlotBits);
                for (int i = 0; i < n; i++)
                {
                    long e = _buckets[i];
                    _buckets[i] = e < shift ? int.MinValue : (int)(e - shift);
                }
            }
            _streamPos -= shift;
            _inputEnd -= shift;
            _matchStart -= shift;
            _bufBase = 0;
        }
        if (_bufLen + incoming + BufferSlack > _buf.Length) GrowBuffer(_bufLen + incoming);
    }

    private void GrowBuffer(int needed)
    {
        byte[] nb = _pool.Rent((int)Math.Max(needed + 64L, _buf.Length < _bufCapacity ? Math.Min(_buf.Length * 2L, _bufCapacity) : Math.Min(_buf.Length * 2L, int.MaxValue - 64)));
        Buffer.BlockCopy(_buf, 0, nb, 0, _bufLen);
        _pool.Return(_buf);
        _buf = nb;
    }

    private int Index(long virtualPos) => (int)(virtualPos - _bufBase);

    // ------------------------------------------------------------------ match finding

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Read32(byte[] b, int i)
    {
        uint v = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref MemoryMarshal.GetReference(b.AsSpan()), (nuint)(uint)i));
        return BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash4(byte[] b, int i) => Read32(b, i) * 0x1E35A7BDu;

    /// <summary>
    /// Hash of the key at <paramref name="i"/>, 32 bits: its top bits pick the bucket and the eight below them are the
    /// slot's tag. Four bytes, or five as in the reference's H6.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint BucketKey<THash>(int i) where THash : struct, IBucketHash => KeyAt<THash>(ref MemoryMarshal.GetReference(_buf.AsSpan()), i);

    /// <summary>Hash of the low <see cref="GreedyHashBytes"/> bytes of <paramref name="w"/> into 64 - <paramref name="shift64"/> bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashGreedy(ulong w, int shift64) => (int)(((w << (64 - 8 * GreedyHashBytes)) * GreedyHashMul) >> shift64);

    /// <summary>Hash of the low 5 bytes of <paramref name="w"/> for the quick table (reference H4 HASH_LEN 5).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashQuick(ulong w, int shift64) => (int)(((w << (64 - 8 * 6)) * GreedyHashMul) >> shift64);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Read64(ref byte bufRef, int i)
    {
        ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bufRef, (nuint)(uint)i));
        return BitConverter.IsLittleEndian ? w : BinaryPrimitives.ReverseEndianness(w);
    }

    /// <summary>Little-endian 8-byte word at <paramref name="i"/>, or the 4-byte word zero-extended when fewer than 8 bytes remain before <paramref name="limit"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong WordAt(ref byte bufRef, int i, int limit)
    {
        if (i + 8 <= limit)
        {
            ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bufRef, (nuint)(uint)i));
            return BitConverter.IsLittleEndian ? w : BinaryPrimitives.ReverseEndianness(w);
        }
        uint v = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bufRef, (nuint)(uint)i));
        return BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);
    }

    /// <summary>
    /// Indexes positions [<paramref name="from"/>, <paramref name="to"/>), all with a whole key before the block end.
    /// Out of line and with the tables in locals: inlined, it reloaded every table from the encoder on each key, and
    /// on Arm that was a sixth of a quality 5 parse.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InsertRange<THash>(long from, long to) where THash : struct, IBucketHash
    {
        ref byte buf = ref MemoryMarshal.GetReference(_buf.AsSpan());
        ref int buckets = ref MemoryMarshal.GetReference(_buckets.AsSpan());
        ref ushort bucketNum = ref MemoryMarshal.GetReference(_bucketNum.AsSpan());
        ref byte tags = ref MemoryMarshal.GetReference(_tags.AsSpan());
        int shift = _hashShift, slotBits = _slotBits, slotMask = _slotMask, tagBase = _tagBase;
        int i = Index(from);
        for (long p = from; p < to; p++, i++)
        {
            uint key = KeyAt<THash>(ref buf, i);
            int h = (int)(key >> shift);
            ushort n = Unsafe.Add(ref bucketNum, (nuint)(uint)h);
            int slot = (h << slotBits) + (n & slotMask);
            Unsafe.Add(ref buckets, (nuint)(uint)slot) = (int)p;
            if (default(THash).TagSlots != 0) Unsafe.Add(ref tags, (nuint)(uint)(tagBase + slot)) = (byte)(key >> (shift - 8));
            Unsafe.Add(ref bucketNum, (nuint)(uint)h) = (ushort)(n + 1);
        }
    }

    /// <summary><see cref="BucketKey"/> from a buffer reference the caller holds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint KeyAt<THash>(ref byte buf, int i) where THash : struct, IBucketHash
    {
        // Eight bytes are readable at any key (BufferSlack); those past it are shifted out.
        if (default(THash).FiveBytes) return (uint)(((Read64(ref buf, i) << 24) * GreedyHashMul) >> 32);
        uint w = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref buf, (nuint)(uint)i));
        if (!BitConverter.IsLittleEndian) w = BinaryPrimitives.ReverseEndianness(w);
        return w * 0x1E35A7BDu;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InsertBucket<THash>(uint key, long vpos) where THash : struct, IBucketHash
    {
        int h = (int)(key >> _hashShift);
        ushort n = _bucketNum[h];
        int slot = (h << _slotBits) + (n & _slotMask);
        _buckets[slot] = (int)vpos;
        if (default(THash).TagSlots != 0) _tags[_tagBase + slot] = (byte)(key >> (_hashShift - 8));
        _bucketNum[h] = (ushort)(n + 1);
    }

    /// <summary>
    /// Greedy parser for the fast qualities: one hash-table probe per position, 4-byte tag check, no chains,
    /// no lazy matching, and skipping acceleration through incompressible stretches.
    /// </summary>
    private void FindCommandsGreedy<TMode>(long end) where TMode : struct, IGreedyMode
    {
        _numCommands = 0;
        long pos = _streamPos;
        long insertStart = pos;
        long bufBase = _bufBase;
        byte[] buf = _buf;
        ref byte bufRef = ref MemoryMarshal.GetReference(buf.AsSpan());
        ref int head = ref MemoryMarshal.GetReference(_head.AsSpan());
        int shift = _hashShift;
        long minCand = Math.Max(_matchStart, 0);
        long maxBackward = _maxBackward;
        bool haveDict = _dictHead.Length != 0;
        int shift64 = 64 - _hashBits;
        int endIdx = (int)(end - bufBase);
        int interiorEnd = endIdx - 8;     // idx <= interiorEnd: eight readable bytes, one unaligned load
        int skip = 32;
        int idx = (int)(pos - bufBase);
        long c;
        int ci;
        // The earliest stream position a copy may start at, and the last distance used (quality 2 probes it).
        // Never below the buffer start: a prefix-dictionary distance can outlive the dictionary in the cache.
        int minIdx = Math.Max((int)(minCand - bufBase), 0);
        int lastDist = _distCache[0];
        // Interior loop. The word of the next probe position is loaded before the candidate is checked, so
        // the table load of the next iteration does not wait on this iteration's compare (reference trawl loop).
        if (idx <= interiorEnd)
        {
            ulong w = Read64(ref bufRef, idx);
            int h = HashGreedy(w, shift64);
            for (;;)
            {
                uint cur = (uint)w;
                ref int slot = ref Unsafe.Add(ref head, (nuint)(uint)h);
                int cand = slot;
                slot = idx;
                int nextIdx = idx + (skip++ >> 5);
                ulong wNext = 0;
                int hNext = 0;
                if (nextIdx <= interiorEnd)
                {
                    // Hash the next probe now and touch its slot, so the table load of the next iteration is
                    // in flight while this candidate is compared.
                    wNext = Read64(ref bufRef, nextIdx);
                    hNext = HashGreedy(wNext, shift64);
                    if (Prefetch.IsSupported)
                    {
                        unsafe { Prefetch.L1(Unsafe.AsPointer(ref Unsafe.Add(ref head, (nuint)(uint)hNext))); }
                    }
                }
                // 0. At quality 2, the last distance first, as the reference's H2 does: it codes in a few bits.
                if (default(TMode).ProbeLast && idx - lastDist >= minIdx)
                {
                    int li = idx - lastDist;
                    uint ltag = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bufRef, (nuint)(uint)li));
                    if (!BitConverter.IsLittleEndian) ltag = BinaryPrimitives.ReverseEndianness(ltag);
                    if (ltag == cur)
                    {
                        ci = li;
                        pos = idx + bufBase;
                        c = ci + bufBase;
                        goto Match;
                    }
                }
                // 1. The table candidate: the buffer index of a stream position (never the prefix dictionary; Slide
                //    clears entries that leave the buffer), so the only remaining condition is the window
                //    distance, tested after the tag matched.
                if (cand != int.MinValue)
                {
                    ci = cand;
                    uint tag = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bufRef, (nuint)(uint)ci));
                    if (!BitConverter.IsLittleEndian) tag = BinaryPrimitives.ReverseEndianness(tag);
                    if (tag == cur && idx - ci <= maxBackward)
                    {
                        pos = idx + bufBase;
                        c = ci + bufBase;
                        goto Match;
                    }
                }
                // 2. The prefix dictionary.
                if (haveDict)
                {
                    int dc = _dictHead[h];
                    pos = idx + bufBase;
                    if (dc != int.MinValue && Index(dc) >= 0 && Read32(buf, Index(dc)) == cur
                        && DistanceFor(pos, dc) is > 0 and var dd && dd <= _maxCodableDistance)
                    {
                        c = dc;
                        ci = Index(dc);
                        goto Match;
                    }
                }
                // Miss: the reference ramp, one byte per lookup for 32 lookups, then two, and so on.
                if (nextIdx > interiorEnd) { idx = nextIdx; pos = idx + bufBase; break; }
                idx = nextIdx;
                w = wNext;
                h = hNext;
                continue;
            Match:
                {
                    int maxLen = (int)Math.Min(end - pos, MaxCopyLength);
                    if (c < 0) maxLen = (int)Math.Min(maxLen, -c);   // a dictionary match cannot run past the dictionary
                    int len = MinMatch + CommonLength(ci + MinMatch, idx + MinMatch, maxLen - MinMatch);
                    int dist = DistanceFor(pos, c);
                    AddCommand((int)(insertStart - bufBase), (int)(pos - insertStart), len, dist);
                    lastDist = _distCache[0];
                    skip = 32;
                    // Insert the first positions of the match (bounded): the next iteration probes pos + len
                    // directly, so a continuing repeat costs one lookup.
                    int limit = Math.Min(len, default(TMode).ProbeLast ? InsertLimitQuality2 : InsertLimit);
                    int k = 1;
                    int fastLimit = Math.Min(limit, interiorEnd - idx + 1);   // idx + k <= interiorEnd
                    for (; k < fastLimit; k++)
                    {
                        Unsafe.Add(ref head, (nuint)(uint)HashGreedy(Read64(ref bufRef, idx + k), shift64)) = idx + k;
                    }
                    for (; k < limit; k++)
                    {
                        if (idx + k + MinMatch <= endIdx) Unsafe.Add(ref head, (nuint)(uint)HashGreedy(WordAt(ref bufRef, idx + k, endIdx), shift64)) = idx + k;
                    }
                    pos += len;
                    idx += len;
                    insertStart = pos;
                    if (idx > interiorEnd) break;
                    w = Read64(ref bufRef, idx);
                    h = HashGreedy(w, shift64);
                }
            }
        }
        // Tail: fewer than eight bytes left at the probe position.
        while (pos + MinMatch <= end)
        {
            idx = (int)(pos - bufBase);
            ulong w = WordAt(ref bufRef, idx, endIdx);
            uint cur = (uint)w;
            int h = HashGreedy(w, shift64);
            ref int slot = ref Unsafe.Add(ref head, (nuint)(uint)h);
            int cand = slot;
            slot = idx;
            if (cand != int.MinValue)
            {
                ci = cand;
                c = ci + bufBase;
                uint tag = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bufRef, (nuint)(uint)ci));
                if (!BitConverter.IsLittleEndian) tag = BinaryPrimitives.ReverseEndianness(tag);
                if (tag == cur && pos - c <= maxBackward) goto TailMatch;
            }
            if (haveDict)
            {
                int dc = _dictHead[h];
                if (dc != int.MinValue && Index(dc) >= 0 && Read32(buf, Index(dc)) == cur)
                {
                    c = dc;
                    ci = Index(dc);
                    goto TailMatch;
                }
            }
            pos += skip++ >> 5;
            continue;
        TailMatch:
            {
                int maxLen = (int)Math.Min(end - pos, MaxCopyLength);
                if (c < 0) maxLen = (int)Math.Min(maxLen, -c);
                int len = MinMatch + CommonLength(ci + MinMatch, idx + MinMatch, maxLen - MinMatch);
                AddCommand((int)(insertStart - bufBase), (int)(pos - insertStart), len, DistanceFor(pos, c));
                skip = 32;
                int limit = Math.Min(len, InsertLimit);
                for (int k = 1; k < limit; k++)
                {
                    if (idx + k + MinMatch <= endIdx) Unsafe.Add(ref head, (nuint)(uint)HashGreedy(WordAt(ref bufRef, idx + k, endIdx), shift64)) = idx + k;
                }
                pos += len;
                insertStart = pos;
            }
        }
        if (insertStart < end)
        {
            AddCommand((int)(insertStart - bufBase), (int)(end - insertStart), 0, 0);
        }
    }

    /// <summary>Length of the common prefix of buf[a..] and buf[b..], at most <paramref name="max"/>; 8 bytes per step.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CommonLength(int a, int b, int max)
    {
        ref byte x = ref Unsafe.Add(ref MemoryMarshal.GetReference(_buf.AsSpan()), (nuint)(uint)a);
        ref byte y = ref Unsafe.Add(ref MemoryMarshal.GetReference(_buf.AsSpan()), (nuint)(uint)b);
        int i = 0;
        int limit8 = max - 8;
#if NET7_0_OR_GREATER
        // Most matches end within the first eight bytes; longer ones are compared 32 bytes at a time.
        if (Vector256.IsHardwareAccelerated && i <= limit8)
        {
            ulong d0 = Unsafe.ReadUnaligned<ulong>(ref x) ^ Unsafe.ReadUnaligned<ulong>(ref y);
            if (d0 != 0) return BitConverter.IsLittleEndian ? TrailingZeroCount(d0) >> 3 : LeadingZeroCount(d0) >> 3;
            i = 8;
            while (i + 32 <= max)
            {
                Vector256<byte> vx = Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref x, (nuint)(uint)i));
                Vector256<byte> vy = Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref y, (nuint)(uint)i));
                uint eq = Vector256.Equals(vx, vy).ExtractMostSignificantBits();
                if (eq != uint.MaxValue) return i + BitOperations.TrailingZeroCount(~eq);
                i += 32;
            }
        }
        else if (Vector128.IsHardwareAccelerated && i <= limit8)
        {
            // ARM64 (AdvSimd): 16 bytes per step; a mismatch is located with two 8-byte lanes, since
            // ExtractMostSignificantBits is not a single instruction there.
            ulong d0 = Unsafe.ReadUnaligned<ulong>(ref x) ^ Unsafe.ReadUnaligned<ulong>(ref y);
            if (d0 != 0) return BitConverter.IsLittleEndian ? TrailingZeroCount(d0) >> 3 : LeadingZeroCount(d0) >> 3;
            i = 8;
            while (i + 16 <= max)
            {
                Vector128<byte> d = Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref x, (nuint)(uint)i)) ^ Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref y, (nuint)(uint)i));
                if (d != Vector128<byte>.Zero)
                {
                    ulong lo = d.AsUInt64().GetElement(0);
                    if (lo != 0) return i + (BitConverter.IsLittleEndian ? TrailingZeroCount(lo) >> 3 : LeadingZeroCount(lo) >> 3);
                    ulong hi = d.AsUInt64().GetElement(1);
                    return i + 8 + (BitConverter.IsLittleEndian ? TrailingZeroCount(hi) >> 3 : LeadingZeroCount(hi) >> 3);
                }
                i += 16;
            }
        }
#endif
        while (i <= limit8)
        {
            ulong diff = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref x, (nuint)(uint)i)) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref y, (nuint)(uint)i));
            if (diff != 0)
            {
                int matched = BitConverter.IsLittleEndian ? TrailingZeroCount(diff) >> 3 : LeadingZeroCount(diff) >> 3;
                return i + matched;
            }
            i += 8;
        }
        while (i < max && Unsafe.Add(ref x, (nuint)(uint)i) == Unsafe.Add(ref y, (nuint)(uint)i)) i++;
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TrailingZeroCount(ulong v)
    {
#if NETSTANDARD2_0
        int n = 0;
        while ((v & 1) == 0) { v >>= 1; n++; }
        return n;
#else
        return BitOperations.TrailingZeroCount(v);
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LeadingZeroCount(ulong v)
    {
#if NETSTANDARD2_0
        int n = 0;
        while ((v & 0x8000000000000000UL) == 0) { v <<= 1; n++; }
        return n;
#else
        return BitOperations.LeadingZeroCount(v);
#endif
    }

    /// <summary>Distance of virtual candidate position <paramref name="cand"/> as seen by the decoder at <paramref name="vpos"/>.</summary>
    private int DistanceFor(long vpos, long cand)
    {
        if (cand >= 0) return (int)(vpos - cand);
        // Dictionary byte: the prefix dictionary floats at max_distance = min(pos, window - 16).
        long maxDistance = Math.Min(vpos, _maxBackward);
        return (int)(maxDistance - cand);
    }

    private bool FindMatch<THash>(long vpos, int maxLen, out int bestLen, out int bestDist, out int bestScore, out long hash, out int lenCode)
        where THash : struct, IBucketHash
    {
        lenCode = 0;
        bestLen = 0;
        bestDist = 0;
        bestScore = MinScore;
        hash = -1;
        if (maxLen < MinMatch) return false;
        byte[] buf = _buf;
        int idx = Index(vpos);
        uint cur = Read32(buf, idx);
        // A five-byte key needs five bytes: with four left only the cached distances and the dictionary are tried.
        bool keyed = !default(THash).FiveBytes || maxLen >= 5;
        uint key = keyed ? BucketKey<THash>(idx) : 0;
        int h = (int)(key >> _hashShift);
        hash = keyed ? key : -1;
        // The bucket line is touched only after the cached-distance probes below. At the deep
        // geometry the table is far larger than cache, so start the fetch now and let the probe
        // work overlap the miss. No pinning: a hint may point at an array the collector has just moved, and a pinned
        // local, even in dead code, cost this parser 2 to 6 percent on Arm (it holds more locals than the JIT tracks).
        if (_prefetchBuckets && keyed && Prefetch.IsX86)
        {
            unsafe
            {
                Prefetch.L1(Unsafe.AsPointer(ref Unsafe.Add(ref MemoryMarshal.GetReference(_buckets.AsSpan()), (nuint)(uint)(h << _slotBits))));
                if (default(THash).TagSlots != 0)
                {
                    Prefetch.L1(Unsafe.AsPointer(ref Unsafe.Add(ref MemoryMarshal.GetReference(_tags.AsSpan()), (nuint)(uint)(_tagBase + (h << _slotBits)))));
                }
            }
        }
        // On Arm, SVE's prefetch, in instantiations of their own (see SvePrefetching).
        if (default(THash).SvePrefetch && keyed)
        {
            unsafe
            {
                Prefetch.L1(Unsafe.AsPointer(ref Unsafe.Add(ref MemoryMarshal.GetReference(_buckets.AsSpan()), (nuint)(uint)(h << _slotBits))));
                if (default(THash).TagSlots != 0)
                {
                    Prefetch.L1(Unsafe.AsPointer(ref Unsafe.Add(ref MemoryMarshal.GetReference(_tags.AsSpan()), (nuint)(uint)(_tagBase + (h << _slotBits)))));
                }
            }
        }
        long minCand = vpos - _maxBackward;
        ref byte bufRef0 = ref MemoryMarshal.GetReference(buf.AsSpan());
        // The cached distances first: they code in a few bits, so they win over longer matches found by hash.
        for (int i = 0; i < _numDistCandidates; ++i)
        {
            int backward = _distCandidates[i];
            long prev = vpos - backward;
            if (backward <= 0 || prev < 0 || prev >= vpos || backward > _maxBackward) continue;
            int pi = Index(prev);
            if (pi < 0) continue;
            // A match that already reaches the end of the buffer cannot be beaten, and the byte-at-bestLen
            // test below would read one past the last valid byte.
            if (bestLen >= maxLen) break;
            if (Unsafe.Add(ref bufRef0, (nuint)(uint)(pi + bestLen)) != Unsafe.Add(ref bufRef0, (nuint)(uint)(idx + bestLen))) continue;
            // Three bytes at any cached distance and two at the first two, as the reference takes them: they code in
            // a few bits, and on this corpus they are worth 2 to 3 percent at every bucket quality.
            int clen = CommonLength(pi, idx, maxLen);
            if (clen < 3 && (clen != 2 || i >= 2)) continue;
            // No distance-bit penalty here, plus the reference's bonus, minus a penalty for the later slots.
            int cscore = 135 * clen + 15;
            if (i != 0) cscore -= 39 + ((0x1CA10 >> (i & 0xE)) & 0xE);
            if (cscore > bestScore)
            {
                bestScore = cscore;
                bestLen = clen;
                bestDist = backward;
            }
        }
        int n = keyed ? _bucketNum[h] : 0;
        ref int bucket = ref Unsafe.Add(ref MemoryMarshal.GetReference(_buckets.AsSpan()), h << _slotBits);
        ref byte bufRef = ref bufRef0;
        if (default(THash).TagSlots != 0)
        {
            // An empty bucket has nothing but what the pooled tables held before.
            if (n != 0) TaggedSearch<THash>(ref bucket, h, (byte)(key >> (_hashShift - 8)), n, vpos, idx, cur, maxLen, minCand, ref bestLen, ref bestDist, ref bestScore);
        }
        else if (n != 0 && bestLen < maxLen)
        {
            int slots = Math.Min(n, 1 << _slotBits);
            // Stream positions fit an int here, and one below the window or the buffer ends the walk.
            int position = (int)vpos;
            int oldest = (int)Math.Max(minCand, _bufBase);
            if (oldest < 0) oldest = 0;   // the prefix dictionary has tables of its own
            int toIndex = idx - position;
            // A better match agrees in the four bytes up to the one after the best length, which few others do. Newest
            // first: this filter relies on the nearest equal-length candidate coming first.
            int tail = Math.Max(bestLen, 3) - 3;
            uint tailBytes = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bufRef, (nuint)(uint)(idx + tail)));
            for (int k = 1; k <= slots; k++)
            {
                int c = Unsafe.Add(ref bucket, (nuint)(uint)((n - k) & _slotMask));
                if (c >= position) continue;
                if (c < oldest) break;          // entries only get older from here
                int ci = c + toIndex;
                if (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bufRef, (nuint)(uint)(ci + tail))) != tailBytes || Read32(buf, ci) != cur) continue;
                int len = MinMatch + CommonLength(ci + MinMatch, idx + MinMatch, maxLen - MinMatch);
                int distance = position - c;
                int score = Score(len, distance);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestLen = len;
                    bestDist = distance;
                    if (len >= _q.NiceLength || len >= maxLen) break;
                    tail = len - 3;
                    tailBytes = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bufRef, (nuint)(uint)(idx + tail)));
                }
            }
        }
        if (_dictBuckets.Length != 0 && keyed) ProbeDictionary(h, idx, cur, maxLen, vpos, ref bestLen, ref bestDist, ref bestScore);
        if (bestScore == MinScore && _staticDictionary) SearchStaticDictionary(idx, cur, maxLen, vpos, ref bestLen, ref bestDist, ref bestScore, ref lenCode);
        return bestLen != 0;
    }

    /// <summary>
    /// The reference's SearchInStaticDictionary with its TestStaticDictionaryItem: two slots for the hash of the next
    /// four bytes, each one word, taken whole or with up to nine bytes cut from its end. Gives up for good once fewer
    /// than one lookup in 128 has matched.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SearchStaticDictionary(int idx, uint cur, int maxLen, long vpos, ref int bestLen, ref int bestDist, ref int bestScore, ref int lenCode)
    {
        if (_dictNumMatches < (_dictNumLookups >> 7)) return;
        int key = StaticDictionaryHash.Hash14(cur) << 1;
        // Dictionary words sit beyond the window and the prefix dictionary.
        long dictionaryDistance = Math.Min(vpos + _streamOffset, _maxBackward) + _dictLength;
        ReadOnlySpan<byte> dict = StaticDictionary.Data;
        ReadOnlySpan<byte> sizeBits = StaticDictionary.SizeBitsByLength;
        ReadOnlySpan<int> offsets = StaticDictionary.OffsetsByLength;
        ref byte input = ref Unsafe.Add(ref MemoryMarshal.GetReference(_buf.AsSpan()), idx);
        for (int i = 0; i < 2; ++i, ++key)
        {
            _dictNumLookups++;
            int len = _sdLengths[key];
            if (len == 0 || len > maxLen) continue;
            int wordIdx = _sdWords[key];
            ReadOnlySpan<byte> word = dict.Slice(offsets[len] + len * wordIdx, len);
            int matchLen = 0;
            while (matchLen < len && word[matchLen] == Unsafe.Add(ref input, matchLen)) matchLen++;
            // Only the identity and the omit-last-1..9 transforms are tried.
            if (matchLen + 10 <= len || matchLen == 0) continue;
            int cut = len - matchLen;
            int transformId = (cut << 2) + (int)((CutoffTransforms >> (cut * 6)) & 0x3F);
            long backward = dictionaryDistance + 1 + wordIdx + ((long)transformId << sizeBits[len]);
            if (backward > _maxCodableDistance) continue;
            int score = Score(matchLen, (int)backward);
            if (score < bestScore) continue;
            bestLen = matchLen;
            bestDist = (int)backward;
            bestScore = score;
            lenCode = len;
            _dictNumMatches++;
        }
    }

    /// <summary>Transform ids of the OmitLast(N) transforms, 6 bits per N (the reference's kCutoffTransforms).</summary>
    private const ulong CutoffTransforms = 0x071B520ADA2D3200UL;

    /// <summary>
    /// The bucket walk with tags: one vector compare finds the slots whose tag agrees, and those are visited newest
    /// first, the order and the candidates of the plain walk minus the ones that cannot match.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TaggedSearch<THash>(ref int bucket, int h, byte tag, int n, long vpos, int idx, uint cur, int maxLen, long minCand,
        ref int bestLen, ref int bestDist, ref int bestScore) where THash : struct, IBucketHash
    {
        int w = default(THash).TagSlots;
        int rot = n & (w - 1);
        ref byte tags = ref Unsafe.Add(ref MemoryMarshal.GetReference(_tags.AsSpan()), _tagBase + (h << _slotBits));
        ulong m = TagMask(ref tags, w, tag);
        // Rotate so bit b stands for slot (b + rot) mod w: the oldest slot at bit 0, the newest at bit w - 1.
        ulong r = w == 64 ? (m >> rot) | (m << ((64 - rot) & 63)) : ((m >> rot) | (m << (w - rot))) & ((1UL << w) - 1);
        // Fewer inserts than slots: only the newest n slots have been written.
        if (n < w) r &= ~((1UL << (w - n)) - 1);
        ref byte bufRef = ref MemoryMarshal.GetReference(_buf.AsSpan());
        byte[] buf = _buf;
        while (r != 0)
        {
            int b = 63 - LeadingZeroCount(r);
            r ^= 1UL << b;
            long c = Unsafe.Add(ref bucket, (b + rot) & (w - 1));
            if (c >= vpos) continue;
            if (c < minCand && c >= 0) break;          // entries only get older from here
            int ci = Index(c);
            if (ci < 0) break;
            if (bestLen >= maxLen) break;
            if (Unsafe.Add(ref bufRef, ci + bestLen) != Unsafe.Add(ref bufRef, idx + bestLen)) continue;
            if (Read32(buf, ci) != cur) continue;
            int len = MinMatch + CommonLength(ci + MinMatch, idx + MinMatch, maxLen - MinMatch);
            int distance = DistanceFor(vpos, c);
            if (distance <= 0 || distance > Constants.MaxAllowedDistance) continue;
            int score = Score(len, distance);
            if (score > bestScore)
            {
                bestScore = score;
                bestLen = len;
                bestDist = distance;
                if (len >= _q.NiceLength) break;
            }
        }
    }

#if NET7_0_OR_GREATER
    private static bool TagsAccelerated => Vector128.IsHardwareAccelerated;
#else
    private const bool TagsAccelerated = false;
#endif

    /// <summary>
    /// Bytes from the start of <paramref name="a"/> to its first 64-byte boundary. Arrays this large live on the
    /// large-object heap, which is not compacted unless an application asks for it; if it is, only the alignment
    /// is lost.
    /// </summary>
    private static unsafe int AlignmentOffset(byte[] a)
    {
        fixed (byte* p = a)
        {
            return (int)((64 - ((nuint)p & 63)) & 63);
        }
    }

    /// <summary>Bit s set when tags[s] equals <paramref name="tag"/>, for s below <paramref name="w"/> (16, 32 or 64).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong TagMask(ref byte tags, int w, byte tag)
    {
#if NET7_0_OR_GREATER
        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<byte> t = Vector128.Create(tag);
            if (w == 16) return Vector128.Equals(Vector128.LoadUnsafe(ref tags), t).ExtractMostSignificantBits();
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<byte> t2 = Vector256.Create(tag);
                ulong lo = Vector256.Equals(Vector256.LoadUnsafe(ref tags), t2).ExtractMostSignificantBits();
                if (w == 32) return lo;
                return lo | ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref tags, 32), t2).ExtractMostSignificantBits() << 32);
            }
            ulong mask = 0;
            for (int k = 0; k < w; k += 16)
            {
                mask |= (ulong)Vector128.Equals(Vector128.LoadUnsafe(ref tags, (nuint)k), t).ExtractMostSignificantBits() << k;
            }
            return mask;
        }
#endif
        ulong result = 0;
        for (int k = 0; k < w; k++)
        {
            if (Unsafe.Add(ref tags, k) == tag) result |= 1UL << k;
        }
        return result;
    }

    /// <summary>Sweeps the prefix-dictionary bucket for hash <paramref name="h"/>.</summary>
    private void ProbeDictionary(int h, int idx, uint cur, int maxLen, long vpos, ref int bestLen, ref int bestDist, ref int bestScore)
    {
        byte[] buf = _buf;
        ref byte dictBufRef = ref MemoryMarshal.GetReference(buf.AsSpan());
        int n = _dictBucketNum[h];
        int slots = Math.Min(n, 1 << _slotBits);
        int bucketBase = h << _slotBits;
        for (int k = 1; k <= slots; k++)
        {
            int cand = _dictBuckets[bucketBase + ((n - k) & _slotMask)];
            int ci = Index(cand);
            if (ci < 0) return;
            int dictMax = Math.Min(maxLen, -cand);   // a dictionary match cannot run past the dictionary
            if (bestLen >= dictMax) continue;
            if (Read32(buf, ci) != cur) continue;
            if (Unsafe.Add(ref dictBufRef, ci + bestLen) != Unsafe.Add(ref dictBufRef, idx + bestLen)) continue;
            int len = MinMatch + CommonLength(ci + MinMatch, idx + MinMatch, dictMax - MinMatch);
            int distance = DistanceFor(vpos, cand);
            if (distance <= 0 || distance > _maxCodableDistance) continue;
            int score = Score(len, distance);
            if (score > bestScore)
            {
                bestScore = score;
                bestLen = len;
                bestDist = distance;
                if (len >= _q.NiceLength) return;
            }
        }
    }

    /// <summary>Reference scoring: 135 per matched byte, 30 per distance bit (hash.h BackwardReferenceScore).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Score(int len, int distance) => 135 * len - 30 * BitOperations.Log2((uint)distance);

    /// <summary>Matches must score above this to be taken (hash.h kMinScore, relative to the score base): a
    /// 4-byte match further than about 2^14 bytes costs more than its literals.</summary>
    private const int MinScore = 100;


    /// <summary>Returns the short distance code for <paramref name="distance"/> if one applies (0..15), else -1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ShortCode(int distance)
    {
        if (_coldDistances) return ShortCodeColdCache(distance);
        // The reference's ComputeDistanceCode: the last two distances exactly, then within three of either, then
        // the older two. Two range tests replace twelve comparisons.
        ref int c = ref MemoryMarshal.GetReference(_distCache.AsSpan());
        int c0 = c;
        int c1 = Unsafe.Add(ref c, 1);
        if (distance == c0) return 0;
        if (distance == c1) return 1;
        uint offset0 = (uint)(distance + 3 - c0);
        if (offset0 < 7) return (int)((0x9750468u >> (int)(4 * offset0)) & 0xF);
        uint offset1 = (uint)(distance + 3 - c1);
        if (offset1 < 7) return (int)((0xFDB1ACEu >> (int)(4 * offset1)) & 0xF);
        if (distance == Unsafe.Add(ref c, 2)) return 2;
        if (distance == Unsafe.Add(ref c, 3)) return 3;
        return -1;
    }

    /// <summary>With an unknown cache before it, an encoder may use only the entries it pushed itself.</summary>
    private int ShortCodeColdCache(int distance)
    {
        int usable = Math.Min(_distPushed, 4);
        int[] c = _distCache;
        if (usable >= 1 && distance == c[0]) return 0;
        if (usable >= 2 && distance == c[1]) return 1;
        if (usable >= 1)
        {
            uint offset0 = (uint)(distance + 3 - c[0]);
            if (offset0 < 7) return (int)((0x9750468u >> (int)(4 * offset0)) & 0xF);
        }
        if (usable >= 2)
        {
            uint offset1 = (uint)(distance + 3 - c[1]);
            if (offset1 < 7) return (int)((0xFDB1ACEu >> (int)(4 * offset1)) & 0xF);
        }
        if (usable >= 3 && distance == c[2]) return 2;
        if (usable >= 4 && distance == c[3]) return 3;
        return -1;
    }

    private void PushDistance(int distance)
    {
        // The cache always holds four entries.
        ref int c = ref MemoryMarshal.GetReference(_distCache.AsSpan());
        Unsafe.Add(ref c, 3) = Unsafe.Add(ref c, 2);
        Unsafe.Add(ref c, 2) = Unsafe.Add(ref c, 1);
        Unsafe.Add(ref c, 1) = c;
        c = distance;
        _distPushed++;
        if (_numDistCandidates != 0) PrepareDistanceCandidates();
    }

    /// <summary>Port of PrepareDistanceCache: the four cached distances, then the near neighbours of the first two.</summary>
    private void PrepareDistanceCandidates()
    {
        int n = _numDistCandidates;
        if (n == 0) return;
        int[] c = _distCandidates;
        c[0] = _distCache[0]; c[1] = _distCache[1]; c[2] = _distCache[2]; c[3] = _distCache[3];
        if (n > 4)
        {
            int last = c[0];
            c[4] = last - 1; c[5] = last + 1;
            c[6] = last - 2; c[7] = last + 2;
            c[8] = last - 3; c[9] = last + 3;
            if (n > 10)
            {
                int prev = c[1];
                c[10] = prev - 1; c[11] = prev + 1;
                c[12] = prev - 2; c[13] = prev + 2;
                c[14] = prev - 3; c[15] = prev + 3;
            }
        }
    }

    /// <summary>Records a command and counts its symbols; <paramref name="literalIdx"/> is the buffer index of the literal run.</summary>
    private void AddCommand(int literalIdx, int insertLength, int copyLength, int distance) => AddCommand(literalIdx, insertLength, copyLength, distance, 0);

    /// <summary>
    /// As above; a nonzero <paramref name="lenCode"/> marks a static-dictionary reference, whose length code is the
    /// word's length and whose distance is never a cached one and never enters the cache.
    /// </summary>
    private void AddCommand(int literalIdx, int insertLength, int copyLength, int distance, int lenCode)
    {
        if (_numCommands == _commands.Length) Array.Resize(ref _commands, _commands.Length * 2);
        if (insertLength != 0)
        {
            ref byte lit = ref Unsafe.Add(ref MemoryMarshal.GetReference(_buf.AsSpan()), (nuint)(uint)literalIdx);
            ref uint h0 = ref MemoryMarshal.GetReference(_litHisto4.AsSpan());
            ref uint h1 = ref Unsafe.Add(ref h0, 256);
            ref uint h2 = ref Unsafe.Add(ref h0, 512);
            ref uint h3 = ref Unsafe.Add(ref h0, 768);
            int j = 0;
            for (; j + 4 <= insertLength; j += 4)
            {
                Unsafe.Add(ref h0, Unsafe.Add(ref lit, (nuint)(uint)j))++;
                Unsafe.Add(ref h1, Unsafe.Add(ref lit, (nuint)(uint)(j + 1)))++;
                Unsafe.Add(ref h2, Unsafe.Add(ref lit, (nuint)(uint)(j + 2)))++;
                Unsafe.Add(ref h3, Unsafe.Add(ref lit, (nuint)(uint)(j + 3)))++;
            }
            for (; j < insertLength; j++) Unsafe.Add(ref h0, Unsafe.Add(ref lit, (nuint)(uint)j))++;
        }
        int code;
        if (copyLength == 0)
        {
            code = 0; // unused
        }
        else if (lenCode != 0)
        {
            code = distance + Constants.NumDistanceShortCodes - 1;
        }
        else
        {
            int sc = ShortCode(distance);
            if (sc >= 0)
            {
                code = sc;
                if (sc != 0) PushDistance(distance);
            }
            else
            {
                code = distance + Constants.NumDistanceShortCodes - 1;
                PushDistance(distance);
            }
        }
        int copyCode;
        bool implicitDistance = false;
        ushort distPrefix = 0;
        uint distExtra = 0;
        if (copyLength == 0)
        {
            copyCode = GetCopyLengthCode(4);
        }
        else
        {
            copyCode = GetCopyLengthCode(lenCode != 0 ? lenCode : copyLength);
            implicitDistance = code == 0;
            PrefixEncodeCopyDistance(code, out int dcode, out int nExtra, out distExtra);
            distPrefix = (ushort)(dcode | (nExtra << 10));
        }
        int cmdCode = CombineLengthCodes(GetInsertLengthCode(insertLength), copyCode, implicitDistance);
        _cmdHisto[cmdCode]++;
        if (copyLength != 0 && cmdCode >= 128) _distHisto[distPrefix & 0x3FF]++;
        _commands[_numCommands++] = new Command
        {
            InsertLength = insertLength, CopyLength = lenCode != 0 ? copyLength | (((lenCode - copyLength) & 0x7F) << 25) : copyLength,
            CmdPrefix = (ushort)cmdCode, DistPrefix = distPrefix, DistExtra = distExtra,
        };
    }

    /// <summary>Parses [_streamPos, end) into commands with the bucket hasher and lazy matching.</summary>
    private void FindCommands<THash>(long end) where THash : struct, IBucketHash
    {
        int keyLength = default(THash).FiveBytes ? 5 : MinMatch;
        _numCommands = 0;
        long pos = _streamPos;
        long insertStart = pos;
        bool lazy = _q.Lazy;
        int nice = _q.NiceLength;
        // Reference random-data heuristics: after a spree of misses, probe every second byte, then every fourth.
        int spree = _q.NiceLength >= 512 ? 512 : 64;   // LiteralSpreeLengthForSparseSearch: 512 for quality 9+
        long applyRandom = pos + spree;
        while (pos < end)
        {
            int maxLen = (int)Math.Min(end - pos, MaxCopyLength);
            if (!FindMatch<THash>(pos, maxLen, out int len, out int dist, out int score, out long h, out int lenCode))
            {
                if (h >= 0) InsertBucket<THash>((uint)h, pos);
                pos++;
                if (pos > applyRandom)
                {
                    int step = pos > applyRandom + 4 * spree ? 4 : 2;
                    long jump = Math.Min(pos + 4 * step, end - keyLength);
                    for (; pos < jump; pos += step) InsertBucket<THash>(BucketKey<THash>(Index(pos)), pos);
                }
                continue;
            }
            if (h >= 0) InsertBucket<THash>((uint)h, pos);
            // The reference's lazy matching: up to four literals in a row while the next byte's match scores clearly
            // better, at any length (a length gate here cost 0.3 percent of output).
            for (int delayed = 0; lazy && delayed < 4 && pos + 1 + MinMatch <= end; delayed++)
            {
                int maxLen2 = (int)Math.Min(end - pos - 1, MaxCopyLength);
                if (!FindMatch<THash>(pos + 1, maxLen2, out int len2, out int dist2, out int score2, out long h2, out int lenCode2) || score2 < score + 175) break;
                // Emit the current byte as a literal and take the better match at pos + 1.
                if (h2 >= 0) InsertBucket<THash>((uint)h2, pos + 1);
                pos++;
                len = len2;
                dist = dist2;
                score = score2;
                lenCode = lenCode2;
            }
            applyRandom = pos + 2 * len + spree;
            AddCommand(Index(insertStart), (int)(pos - insertStart), len, dist, lenCode);
            // Hash the covered positions so later repeats of the match are found (bounded for long matches).
            long insertEnd = Math.Min(pos + Math.Min(len, nice), end - keyLength + 1);
            if (pos + 1 < insertEnd) InsertRange<THash>(pos + 1, insertEnd);
            pos += len;
            insertStart = pos;
        }
        if (insertStart < end)
        {
            AddCommand(Index(insertStart), (int)(end - insertStart), 0, 0);
        }
    }

    /// <summary>
    /// Quality 4 parser modelled on the reference's H4 hasher: a direct-mapped table probed at four neighbouring
    /// keys (6-byte hash), the last distance probed first, one-step lazy matching up to four times, every
    /// position of a match stored, and the reference scoring with its acceptance threshold. Every invariant
    /// lives in a local; the search is inlined.
    /// </summary>
    private void FindCommandsQuick<TSweep>(long end) where TSweep : struct, IQuickSweep
    {
        _numCommands = 0;
        long pos = _streamPos;
        long insertStart = pos;
        long bufBase = _bufBase;
        int endIdx = (int)(end - bufBase);
        ref byte bufRef = ref MemoryMarshal.GetReference(_buf.AsSpan());
        ref int head = ref MemoryMarshal.GetReference(_head.AsSpan());
        int mask = (1 << _hashBits) - 1;
        int shift64 = 64 - _hashBits;
        long minCand = Math.Max(_matchStart, 0);
        long maxBackward = _maxBackward;
        bool haveDict = _dictHead.Length != 0;
        int lastDist = _distCache[0];
        long applyRandom = pos + 64;      // reference LiteralSpreeLengthForSparseSearch for quality < 9
        int wiggle = (default(TSweep).Count - 1) << 3;
        // Quality 3 takes the first match: with two-byte last-distance copies, lazy matching bought it 1.5 percent
        // of size for 15 percent of time, which took it past native's.
        int maxDelayed = _q.Lazy ? 4 : 0;
        while (pos + MinMatch <= end)
        {
            int maxLen = (int)(end - pos);   // blocks are far below MaxCopyLength
            QuickSearch<TSweep>(ref bufRef, ref head, mask, shift64, minCand, maxBackward, bufBase, haveDict, lastDist, pos, maxLen, 0, endIdx, out int len, out int dist, out int score);
            if (score > MinScore)
            {
                for (int delayed = 0; delayed < maxDelayed && pos + 1 + MinMatch <= end; delayed++)
                {
                    int maxLen2 = maxLen - 1;
                    QuickSearch<TSweep>(ref bufRef, ref head, mask, shift64, minCand, maxBackward, bufBase, haveDict, lastDist, pos + 1, maxLen2, Math.Min(len - 1, maxLen2), endIdx, out int len2, out int dist2, out int score2);
                    if (score2 < score + 175) break;
                    // One literal now, the better match from the next byte.
                    pos++;
                    maxLen = maxLen2;
                    len = len2;
                    dist = dist2;
                    score = score2;
                }
                applyRandom = pos + 2 * len + 64;
                AddCommand((int)(insertStart - bufBase), (int)(pos - insertStart), len, dist);
                lastDist = dist;
                // Store the covered positions (from +2; +0 and +1 were stored by the searches), skipping the
                // start of a run shorter than the match so RLE data does not poison the table.
                long rangeStart = pos + 2;
                long rangeEnd = Math.Min(pos + len, end - MinMatch + 1);
                if (dist < (len >> 2)) rangeStart = Math.Min(rangeEnd, Math.Max(rangeStart, pos + len - ((long)dist << 2)));
                for (long q = rangeStart; q < rangeEnd; q++)
                {
                    int key = HashQuick(WordAt(ref bufRef, (int)(q - bufBase), endIdx), shift64);
                    Unsafe.Add(ref head, (nuint)(uint)((key + ((int)q & wiggle)) & mask)) = (int)q;
                }
                pos += len;
                insertStart = pos;
            }
            else
            {
                pos++;
                if (pos > applyRandom)
                {
                    // Sparse search through a literal spree (reference random-data heuristics): every second
                    // byte after 64 misses, every fourth after 320, storing the visited positions.
                    int step = pos > applyRandom + 4 * 64 ? 4 : 2;
                    long jump = Math.Min(pos + 4 * step, end - MinMatch);
                    for (; pos < jump; pos += step)
                    {
                        int key = HashQuick(WordAt(ref bufRef, (int)(pos - bufBase), endIdx), shift64);
                        Unsafe.Add(ref head, (nuint)(uint)((key + ((int)pos & wiggle)) & mask)) = (int)pos;
                    }
                }
            }
        }
        if (insertStart < end)
        {
            AddCommand((int)(insertStart - bufBase), (int)(end - insertStart), 0, 0);
        }
    }

    /// <summary>
    /// One search of the quick table at <paramref name="vpos"/>; only matches longer than <paramref name="bestLenIn"/>
    /// are considered. Stores the position afterwards (reference FindLongestMatch order).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void QuickSearch<TSweep>(ref byte bufRef, ref int head, int mask, int shift64, long minCand, long maxBackward, long bufBase, bool haveDict, int lastDist,
        long vpos, int maxLen, int bestLenIn, int endIdx, out int outLen, out int outDist, out int outScore) where TSweep : struct, IQuickSweep
    {
        outLen = 0;
        outDist = 0;
        outScore = MinScore;
        int idx = (int)(vpos - bufBase);
        ulong w = WordAt(ref bufRef, idx, endIdx);
        int key = HashQuick(w, shift64);
        int storeSlot = (key + ((int)vpos & ((default(TSweep).Count - 1) << 3))) & mask;
        if (bestLenIn >= maxLen)
        {
            Unsafe.Add(ref head, (nuint)(uint)storeSlot) = (int)vpos;
            return;
        }
        int bestLen = bestLenIn;
        byte cmp = Unsafe.Add(ref bufRef, (nuint)(uint)(idx + bestLen));
        int bestScore = MinScore;
        // 1. The last distance (short distance code, hot source). From two bytes, as the reference takes them from
        //    quality 5: a copy at the last distance codes in a few bits. On a system DLL this is 5 percent.
        long c = vpos - lastDist;
        if (c >= minCand && lastDist <= maxBackward)
        {
            int ci = (int)(c - bufBase);
            if (Unsafe.Add(ref bufRef, (nuint)(uint)(ci + bestLen)) == cmp)
            {
                int len = CommonLength(ci, idx, maxLen);
                if (len >= 2)
                {
                    int score = 135 * len + 15;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        outLen = len;
                        outDist = lastDist;
                        outScore = score;
                        bestLen = len;
                        if (len < maxLen) cmp = Unsafe.Add(ref bufRef, (nuint)(uint)(idx + len));
                    }
                }
            }
        }
        // 2. The neighbouring keys (four at quality 4, two at quality 3). A better match agrees in the four bytes up
        //    to the one after the best length, which few others do.
        int tail = Math.Max(bestLen, 3) - 3;
        uint tailBytes = bestLen < maxLen ? Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bufRef, (nuint)(uint)(idx + tail))) : 0;
        for (int i = 0; i < default(TSweep).Count; i++)
        {
            int cand = Unsafe.Add(ref head, (nuint)(uint)((key + (i << 3)) & mask));
            if (cand == int.MinValue) continue;
            int ci = (int)(cand - bufBase);   // live entries are readable (Slide clears the rest)
            if (bestLen >= maxLen) break;
            if (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bufRef, (nuint)(uint)(ci + tail))) != tailBytes) continue;
            int len = CommonLength(ci, idx, maxLen);
            if (len < MinMatch) continue;
            c = cand;
            if (vpos - c > maxBackward) continue;
            int distance = (int)(vpos - c);
            int score = Score(len, distance);
            if (score > bestScore)
            {
                bestScore = score;
                outLen = len;
                outDist = distance;
                outScore = score;
                bestLen = len;
                if (len < maxLen)
                {
                    cmp = Unsafe.Add(ref bufRef, (nuint)(uint)(idx + len));
                    tail = len - 3;
                    tailBytes = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bufRef, (nuint)(uint)(idx + tail)));
                }
            }
        }
        // 3. The prefix dictionary, when nothing was found (cold). The match comes back packed: out arguments to a
        //    call would keep the caller's length, distance and score in memory for the whole parse.
        if (bestScore == MinScore && haveDict)
        {
            long found = QuickDictionary(key, idx, bestLen, cmp, maxLen, vpos);
            if (found != 0)
            {
                outLen = (int)found;
                outDist = (int)(found >> 32);
                outScore = Score(outLen, outDist);
            }
        }
        Unsafe.Add(ref head, (nuint)(uint)storeSlot) = (int)vpos;
    }

    /// <summary>The prefix dictionary's match as length | distance &lt;&lt; 32, or zero.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private long QuickDictionary(int key, int idx, int bestLen, byte cmp, int maxLen, long vpos)
    {
        int dc = _dictHead[key];
        if (dc == int.MinValue || Index(dc) < 0) return 0;
        int ci = Index(dc);
        maxLen = Math.Min(maxLen, -dc);   // a dictionary match cannot run past the dictionary
        if (bestLen >= maxLen || _buf[ci + bestLen] != cmp) return 0;
        int len = CommonLength(ci, idx, maxLen);
        if (len < MinMatch) return 0;
        int distance = DistanceFor(vpos, dc);
        if (distance <= 0 || distance > _maxCodableDistance) return 0;
        return Score(len, distance) > MinScore ? (uint)len | ((long)distance << 32) : 0;
    }

    // ------------------------------------------------------------------ metablock emission

    private void WriteStreamHeader()
    {
        if (_largeWindow)
        {
            _writer.WriteBits(14, (ulong)(((_windowBits & 0x3F) << 8) | 0x11));
        }
        else if (_windowBits == 16)
        {
            _writer.WriteBits(1, 0);
        }
        else if (_windowBits == 17)
        {
            _writer.WriteBits(7, 1);
        }
        else if (_windowBits > 17)
        {
            _writer.WriteBits(4, (ulong)(((_windowBits - 17) << 1) | 1));
        }
        else
        {
            _writer.WriteBits(7, (ulong)(((_windowBits - 8) << 4) | 1));
        }
        if (_concatenable)
        {
            // Empty metadata block so that fragment data starts at a byte boundary.
            WriteEmptyMetadataBlock();
        }
    }

    private void WriteEmptyMetadataBlock()
    {
        _writer.WriteBits(1, 0);   // ISLAST
        _writer.WriteBits(2, 3);   // MNIBBLES = 0 -> metadata
        _writer.WriteBits(1, 0);   // reserved
        _writer.WriteBits(2, 0);   // MSKIPBYTES = 0
        _writer.JumpToByteBoundary();
    }

    private static void EncodeMlen(int length, out ulong bits, out int numBits, out ulong nibblesBits)
    {
        int lg = length == 1 ? 1 : BitOperations.Log2((uint)(length - 1)) + 1;
        int mnibbles = (lg < 16 ? 16 : lg + 3) / 4;
        nibblesBits = (ulong)(mnibbles - 4);
        numBits = mnibbles * 4;
        bits = (ulong)(length - 1);
    }

    private void StoreCompressedMetaBlockHeader(bool isLast, int length)
    {
        _writer.WriteBits(1, isLast ? 1UL : 0UL);
        if (isLast) _writer.WriteBits(1, 0); // ISEMPTY
        EncodeMlen(length, out ulong lenBits, out int nLenBits, out ulong nibblesBits);
        _writer.WriteBits(2, nibblesBits);
        _writer.WriteBits(nLenBits, lenBits);
        if (!isLast) _writer.WriteBits(1, 0); // ISUNCOMPRESSED
    }

    private void StoreUncompressedMetaBlock(ReadOnlySpan<byte> data, bool isLast)
    {
        _writer.WriteBits(1, 0);
        EncodeMlen(data.Length, out ulong lenBits, out int nLenBits, out ulong nibblesBits);
        _writer.WriteBits(2, nibblesBits);
        _writer.WriteBits(nLenBits, lenBits);
        _writer.WriteBits(1, 1);
        _writer.JumpToByteBoundary();
        _writer.WriteBytes(data);
        if (isLast) WriteLastEmptyBlock();
    }

    private void WriteLastEmptyBlock()
    {
        _writer.WriteBits(1, 1); // ISLAST
        _writer.WriteBits(1, 1); // ISLASTEMPTY
        _writer.JumpToByteBoundary();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetInsertLengthCode(int insertlen)
    {
        if (insertlen < 6) return insertlen;
        if (insertlen < 130)
        {
            int nbits = BitOperations.Log2((uint)(insertlen - 2)) - 1;
            return (nbits << 1) + ((insertlen - 2) >> nbits) + 2;
        }
        if (insertlen < 2114) return BitOperations.Log2((uint)(insertlen - 66)) + 10;
        if (insertlen < 6210) return 21;
        if (insertlen < 22594) return 22;
        return 23;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetCopyLengthCode(int copylen)
    {
        if (copylen < 10) return copylen - 2;
        if (copylen < 134)
        {
            int nbits = BitOperations.Log2((uint)(copylen - 6)) - 1;
            return (nbits << 1) + ((copylen - 6) >> nbits) + 4;
        }
        if (copylen < 2118) return BitOperations.Log2((uint)(copylen - 70)) + 12;
        return 23;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CombineLengthCodes(int inscode, int copycode, bool useLastDistance)
    {
        int bits64 = (copycode & 0x7) | ((inscode & 0x7) << 3);
        if (useLastDistance && inscode < 8 && copycode < 16)
        {
            return copycode < 8 ? bits64 : bits64 | 64;
        }
        int offset = 2 * ((copycode >> 3) + 3 * (inscode >> 3));
        offset = (offset << 5) + 0x40 + ((0x520D40 >> offset) & 0xC0);
        return offset | bits64;
    }

    /// <summary>Distance symbol and extra bits for NPOSTFIX = 0, NDIRECT = 0.</summary>
    private static void PrefixEncodeCopyDistance(int distanceCode, out int code, out int nExtra, out uint extra)
    {
        if (distanceCode < Constants.NumDistanceShortCodes)
        {
            code = distanceCode;
            nExtra = 0;
            extra = 0;
            return;
        }
        long dist = (1L << 2) + (distanceCode - Constants.NumDistanceShortCodes);
        int bucket = BitOperations.Log2((ulong)dist) - 1;
        long prefix = (dist >> bucket) & 1;
        long offset = (2 + prefix) << bucket;
        int nbits = bucket;
        code = (int)(Constants.NumDistanceShortCodes + (2 * (nbits - 1) + prefix));
        nExtra = nbits;
        extra = (uint)(dist - offset);
    }

    private void EmitBlock(bool isLast, bool flush)
    {
        int length = (int)(_inputEnd - _streamPos);
        if (!_prepared)
        {
            Prepare(isLast);
            _prepared = true;
        }
        _writer.Reset(_pendingByte, _pendingBits);
        // Sized to the block, which a flush can make far smaller than the largest.
        _writer.Reserve(OutputBound(length));
        if (_onePass == null && _commands.Length < (length >> 2) + 16)
        {
            if (_commands.Length != 0) ArrayPool<Command>.Shared.Return(_commands);
            _commands = ArrayPool<Command>.Shared.Rent((length >> 2) + 16);
        }
        if (!_headerWritten)
        {
            WriteStreamHeader();
            _headerWritten = true;
        }
        if (length > 0)
        {
            EmitDataMetablock(length, isLast && !_concatenable);
        }
        else if (isLast && !_concatenable)
        {
            WriteLastEmptyBlock();
        }
        if (flush || (isLast && _concatenable))
        {
            if ((_writer.BitPosition & 7) != 0) WriteEmptyMetadataBlock();
        }
        // Everything up to the last whole byte is output; the partial byte is carried.
        long bitPos = _writer.BitPosition;
        int wholeBytes = (int)(bitPos >> 3);
        _pendingBits = (int)(bitPos & 7);
        _pendingByte = _pendingBits != 0 ? _writer.Storage[wholeBytes] : 0u;
        if (isLast && _pendingBits != 0)
        {
            // Last block is byte aligned by construction; defensive.
            wholeBytes++;
            _pendingBits = 0;
            _pendingByte = 0;
        }
        _out = _writer.Storage;
        _outPos = 0;
        _outLen = wholeBytes;
    }

    private void EmitDataMetablock(int length, bool isLast)
    {
        if (_q.Zopfli)
        {
            EmitZopfliMetablock(length, isLast);
            return;
        }
        if (_onePass != null)
        {
            if (!_tableWidthChosen) ChooseTableWidth(_streamPos, length);
            EmitOnePass(length, isLast);
            return;
        }
        long start = _streamPos;
        long end = _streamPos + length;
        int saved0 = _distCache[0], saved1 = _distCache[1], saved2 = _distCache[2], saved3 = _distCache[3];
        int savedPushed = _distPushed;
        long startBit = _writer.BitPosition;

        // Histograms are counted by AddCommand during the parse (literals in four stripes, merged here).
        Array.Clear(_litHisto4, 0, 4 * Constants.NumLiteralSymbols);
        Array.Clear(_cmdHisto, 0, Constants.NumCommandSymbols);
        Array.Clear(_distHisto, 0, Constants.DistanceAlphabetSize(0, 0, Constants.LargeMaxDistanceBits));
        if (_q.UseBuckets)
        {
            if (!_bucketHashChosen) ChooseBucketHash(start, length);
            if (!_historyIndexed) IndexHistory();
            if (Prefetch.IsSve)
            {
                if (_bucketHashFive) FindCommands<SvePrefetching<BucketHash5>>(end);
                else if (_tags.Length == 0) FindCommands<SvePrefetching<BucketHash4>>(end);
                else if (_slotBits == 4) FindCommands<SvePrefetching<BucketHash4Tag16>>(end);
                else if (_slotBits == 5) FindCommands<SvePrefetching<BucketHash4Tag32>>(end);
                else FindCommands<SvePrefetching<BucketHash4Tag64>>(end);
            }
            else if (_bucketHashFive) FindCommands<BucketHash5>(end);
            else if (_tags.Length == 0) FindCommands<BucketHash4>(end);
            else if (_slotBits == 4) FindCommands<BucketHash4Tag16>(end);
            else if (_slotBits == 5) FindCommands<BucketHash4Tag32>(end);
            else FindCommands<BucketHash4Tag64>(end);
        }
        else if (_q.Quick)
        {
            if (!_tableWidthChosen) ChooseTableWidth(start, length);
            if (!_historyIndexed) IndexHistory();
            if (_q.Sweep == 2) FindCommandsQuick<Sweep2>(end);
            else FindCommandsQuick<Sweep4>(end);
        }
        else
        {
            if (!_tableWidthChosen && _quality != 2) ChooseTableWidth(start, length);
            if (!_historyIndexed) IndexHistory();
            if (_quality == 2) FindCommandsGreedy<GreedyProbeLast>(end);
            else FindCommandsGreedy<GreedyPlain>(end);
        }
        if (_mb != null)
        {
            StoreSplitMetablock(start, end, length, isLast, saved0, saved1, saved2, saved3, savedPushed, startBit);
            return;
        }
        if (_greedyMb != null)
        {
            StoreGreedyMetablock(start, end, length, isLast, saved0, saved1, saved2, saved3, savedPushed, startBit);
            return;
        }
        StoreTrivialMetablock(start, end, length, isLast, saved0, saved1, saved2, saved3, savedPushed, startBit);
    }

    /// <summary>
    /// Stores [start, end) as a block-split metablock built in one pass, with a static literal context map when
    /// the data justifies one. This is what the fast tier owes its ratio to in the reference encoder.
    /// </summary>
    private void StoreGreedyMetablock(long start, long end, int length, bool isLast, int saved0, int saved1, int saved2, int saved3, int savedPushed, long startBit)
    {
        // No distance-parameter search here: the reference only pays for it in the shortest-path tier, and on a
        // fast parse it costs several times what the whole metablock build does.
        DistanceParams dist = DistanceParams.Create(0, 0, _largeWindow);
        int startIdx = Index(start);
        // Always the UTF-8 contexts, as in the reference below quality 10: the static context maps are built on
        // them, and without one the mode is irrelevant, while checking the data for UTF-8 cost up to a sixth of
        // the encode at quality 7.
        const int contextMode = 2;   // CONTEXT_UTF8
        byte prev1 = start >= 1 ? _buf[startIdx - 1] : (byte)0;
        byte prev2 = start >= 2 ? _buf[startIdx - 2] : (byte)0;
        // A concatenable fragment cannot know the bytes before it, so it cannot model literal contexts.
        uint[]? staticMap = null;
        int numContexts = _concatenable ? 1 : GreedyMetaBlock.ChooseContexts(_buf, startIdx, length, _quality, _sizeHint, out staticMap);
        if (numContexts == 1) staticMap = null;
        _greedyMb!.Reset();
        GreedyMetaBlock.Build(_buf, startIdx, prev1, prev2, contextMode, numContexts, staticMap, dist.AlphabetSizeLimit,
            _commands, _numCommands, _greedyMb);
        MetaBlockBuilder.OptimizeHistograms(dist.AlphabetSizeLimit, _greedyMb);

        StoreCompressedMetaBlockHeader(isLast, length);
        MetaBlockBuilder.Store(_buf, startIdx, prev1, prev2, dist, contextMode, _commands, _numCommands, _greedyMb, _writer);
        if (isLast) _writer.JumpToByteBoundary();

        long compressedBits = _writer.BitPosition - startBit;
        if ((compressedBits + 7) / 8 > length + 4 && length <= Constants.MaxMetablockSize)
        {
            _writer.Truncate(startBit);
            StoreUncompressedMetaBlock(_buf.AsSpan(startIdx, length), isLast);
            _distCache[0] = saved0; _distCache[1] = saved1; _distCache[2] = saved2; _distCache[3] = saved3;
            PrepareDistanceCandidates();
            _distPushed = savedPushed;
        }
        _streamPos = end;
    }

    private static void MergeStripes(uint[] stripes, uint[] merged)
    {
        ref uint s = ref MemoryMarshal.GetReference(stripes.AsSpan(0, 4 * Constants.NumLiteralSymbols));
        ref uint m = ref MemoryMarshal.GetReference(merged.AsSpan(0, Constants.NumLiteralSymbols));
        int k = 0;
#if !NETSTANDARD2_0
        for (; k < Constants.NumLiteralSymbols; k += Vector256<uint>.Count)
        {
            nuint i = (nuint)(uint)k;
            (Vector256.LoadUnsafe(ref s, i) + Vector256.LoadUnsafe(ref s, i + 256) + Vector256.LoadUnsafe(ref s, i + 512) + Vector256.LoadUnsafe(ref s, i + 768)).StoreUnsafe(ref m, i);
        }
#endif
        for (; k < Constants.NumLiteralSymbols; k++) Unsafe.Add(ref m, k) = Unsafe.Add(ref s, k) + Unsafe.Add(ref s, 256 + k) + Unsafe.Add(ref s, 512 + k) + Unsafe.Add(ref s, 768 + k);
    }

    /// <summary>Stores [start, end) as one metablock with one block type and one prefix code per alphabet, from the histograms counted during the parse.</summary>
    private void StoreTrivialMetablock(long start, long end, int length, bool isLast, int saved0, int saved1, int saved2, int saved3, int savedPushed, long startBit)
    {
        uint[] litHisto = _symbols!.LiteralHistogram;
        MergeStripes(_litHisto4, litHisto);
        int pos;
        int distAlphabet = Constants.DistanceAlphabetSize(0, 0, _largeWindow ? Constants.LargeMaxDistanceBits : Constants.MaxDistanceBits);

        StoreCompressedMetaBlockHeader(isLast, length);
        _writer.WriteBits(13, 0); // 1 block type each, NPOSTFIX 0, NDIRECT 0, context mode 0, 1 tree each
        // Extra bits are a function of the prefix code, so the histograms give the exact size of the body.
        long bodyBits = HuffmanEncoder.BuildAndStoreHuffmanTree(litHisto, Constants.NumLiteralSymbols, _symbols.LiteralCodes, _writer);
        bodyBits += HuffmanEncoder.BuildAndStoreHuffmanTree(_cmdHisto, Constants.NumCommandSymbols, _symbols.CommandCodes, _writer, CommandExtraBits);
        bodyBits += HuffmanEncoder.BuildAndStoreHuffmanTree(_distHisto.AsSpan(0, distAlphabet), distAlphabet, _symbols.DistanceCodes, _writer, DistanceExtraBits);

        // If the raw block wins, skip writing the body at all (the same rule as the check after emission, so the
        // output is unchanged).
        {
            long totalBits = _writer.BitPosition - startBit + bodyBits;
            if (isLast) totalBits = (totalBits + 7) & ~7L;
            if ((totalBits + 7) / 8 > length + 4 && length <= Constants.MaxMetablockSize)
            {
                _writer.Truncate(startBit);
                StoreUncompressedMetaBlock(_buf.AsSpan(Index(start), length), isLast);
                _distCache[0] = saved0; _distCache[1] = saved1; _distCache[2] = saved2; _distCache[3] = saved3;
            PrepareDistanceCandidates();
                _distPushed = savedPushed;
                _streamPos = end;
                return;
            }
        }

        // Data, written with the unchecked path. Bound per command: prefix (15) + extras (48) + distance
        // prefix (15) + distance extras (30) bits = 14 bytes; per literal 15 bits = 2 bytes; plus slack.
        pos = Index(start);
        _writer.Reserve(_numCommands * 14 + length * 2 + 64);
        {
            ref byte storage = ref MemoryMarshal.GetReference(_writer.Storage.AsSpan());
            ref byte bufRef = ref MemoryMarshal.GetReference(_buf.AsSpan());
            ref uint litCode = ref MemoryMarshal.GetReference(_symbols.LiteralCodes.AsSpan());
            ref uint cmdCodes = ref MemoryMarshal.GetReference(_symbols.CommandCodes.AsSpan());
            ref uint distCodes = ref MemoryMarshal.GetReference(_symbols.DistanceCodes.AsSpan());
            ref Command commands = ref MemoryMarshal.GetReference(_commands.AsSpan());
            // Bits gather in a register and are stored eight bytes at a time, advancing by whole bytes: no write
            // reads back the byte the previous one stored, so the writes do not form a dependency chain through
            // memory. The byte at the position is zero above it by the writer's invariant.
            long bitPos0 = _writer.BitPosition;
            int bytePos = (int)(bitPos0 >> 3);
            int accBits = (int)(bitPos0 & 7);
            ulong acc = Unsafe.Add(ref storage, (nuint)(uint)bytePos);
            int numCommands = _numCommands;
            for (int c = 0; c < numCommands; c++)
            {
                ref Command cmd = ref Unsafe.Add(ref commands, (nuint)(uint)c);
                int cmdCode = cmd.CmdPrefix;
                ref readonly CommandLut.Entry lut = ref CommandLut.Table[cmdCode];
                uint cc = Unsafe.Add(ref cmdCodes, (nuint)(uint)cmdCode);
                int copyLen = cmd.CopyLength == 0 ? 4 : cmd.CopyLenCode;
                ulong insExtra = (ulong)(cmd.InsertLength - lut.InsertOffset);
                ulong copyExtra = (ulong)(copyLen - lut.CopyOffset);
                int depth = (int)(cc >> 16);
                int extraBits = lut.InsertExtraBits + lut.CopyExtraBits;
                ulong extra = (copyExtra << lut.InsertExtraBits) | insExtra;
                // accBits is at most 7 here, so a write of up to 56 bits fits.
                if (depth + extraBits <= 56)
                {
                    acc |= (((extra << depth) | (cc & 0xFFFF)) << accBits);
                    accBits += depth + extraBits;
                }
                else
                {
                    acc |= (ulong)(cc & 0xFFFF) << accBits;
                    accBits += depth;
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref storage, (nuint)(uint)bytePos), acc);
                    bytePos += accBits >> 3;
                    acc >>= accBits & ~7;
                    accBits &= 7;
                    acc |= extra << accBits;
                    accBits += extraBits;
                }
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref storage, (nuint)(uint)bytePos), acc);
                bytePos += accBits >> 3;
                acc = (accBits >> 3) == 8 ? 0 : acc >> (accBits & ~7);
                accBits &= 7;
                int insertLength = cmd.InsertLength;
                if (insertLength != 0)
                {
                    // At most 15 bits per literal, flushed four bytes at a time.
                    ref byte lit = ref Unsafe.Add(ref bufRef, (nuint)(uint)pos);
                    for (int j = 0; j < insertLength; j++)
                    {
                        uint lc = Unsafe.Add(ref litCode, Unsafe.Add(ref lit, (nuint)(uint)j));
                        acc |= (ulong)(lc & 0xFFFF) << accBits;
                        accBits += (int)(lc >> 16);
                        if (accBits >= 32)
                        {
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref storage, (nuint)(uint)bytePos), acc);
                            bytePos += 4;
                            acc >>= 32;
                            accBits -= 32;
                        }
                    }
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref storage, (nuint)(uint)bytePos), acc);
                    bytePos += accBits >> 3;
                    acc >>= accBits & ~7;
                    accBits &= 7;
                }
                pos += insertLength;
                if (cmd.CopyLength != 0 && cmdCode >= 128)
                {
                    // Distance prefix and its extra bits in one write (at most 15 + 30 bits).
                    uint dc = Unsafe.Add(ref distCodes, (nuint)(uint)(cmd.DistPrefix & 0x3FF));
                    int ddepth = (int)(dc >> 16);
                    acc |= (((ulong)cmd.DistExtra << ddepth) | (dc & 0xFFFF)) << accBits;
                    accBits += ddepth + (cmd.DistPrefix >> 10);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref storage, (nuint)(uint)bytePos), acc);
                    bytePos += accBits >> 3;
                    acc >>= accBits & ~7;
                    accBits &= 7;
                }
                pos += cmd.CopyLen;
            }
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref storage, (nuint)(uint)bytePos), acc);
            long bitPos = ((long)bytePos << 3) + accBits;
            _writer.SetBitPosition(bitPos);
        }
        if (isLast) _writer.JumpToByteBoundary();

        // Uncompressed fallback: if we expanded the data, rewrite as a raw block.
        long compressedBits = _writer.BitPosition - startBit;
        if ((compressedBits + 7) / 8 > length + 4 && length <= Constants.MaxMetablockSize)
        {
            _writer.Truncate(startBit);
            StoreUncompressedMetaBlock(_buf.AsSpan(Index(start), length), isLast);
            // The decoder's distance cache is untouched by an uncompressed block: restore ours.
            _distCache[0] = saved0; _distCache[1] = saved1; _distCache[2] = saved2; _distCache[3] = saved3;
            PrepareDistanceCandidates();
            _distPushed = savedPushed;
        }

        _streamPos = end;
    }

    // ------------------------------------------------------------------ quality 11

    /// <summary>Records a command of the quality-11 parser; the parser maintains the distance cache itself.</summary>
    public void AddZopfliCommand(int literalIdx, int insertLength, int copyLength, int copyLengthCode, int distCode, int distance, bool isDictionary)
    {
        if (_numCommands == _commands.Length) Array.Resize(ref _commands, _commands.Length * 2);
        int insCode = GetInsertLengthCode(insertLength);
        if (copyLength == 0)
        {
            _commands[_numCommands++] = new Command
            {
                InsertLength = insertLength, CopyLength = 0,
                CmdPrefix = (ushort)CombineLengthCodes(insCode, GetCopyLengthCode(4), false), DistPrefix = 0, DistExtra = 0,
            };
            return;
        }
        PrefixEncodeCopyDistance(distCode, out int dcode, out int nExtra, out uint extra);
        if (distCode != 0 && !isDictionary) _distPushed++;
        int delta = copyLengthCode - copyLength;
        _commands[_numCommands++] = new Command
        {
            InsertLength = insertLength, CopyLength = copyLength | ((delta & 0x7F) << 25),
            CmdPrefix = (ushort)CombineLengthCodes(insCode, GetCopyLengthCode(copyLengthCode), distCode == 0),
            DistPrefix = (ushort)(dcode | (nExtra << 10)), DistExtra = extra,
        };
    }

    /// <summary>Stores the positions just before <paramref name="position"/> that the previous chunk could not (the tree needs 128 bytes of lookahead).</summary>
    private void StitchHasher(long position, long dataEnd)
    {
        BinaryTreeHasher hasher = _zopfli!.Hasher;
        long iStart = Math.Max(_matchStart, position - (BinaryTreeHasher.MaxTreeCompLength - 1));
        long iEnd = Math.Min(position, dataEnd - BinaryTreeHasher.MaxTreeCompLength + 1);
        for (long i = iStart; i < iEnd; ++i)
        {
            // The buffer keeps _maxBackward bytes before the block, not the whole window: bound by what is present.
            long maxBackward = Math.Min(Math.Min(_maxBackward + Constants.WindowGap - 1 - Math.Max(Constants.WindowGap - 1, position - i), i - _matchStart), i - _bufBase);
            if (maxBackward > 0) hasher.Store(_buf, _bufBase, i, maxBackward);
        }
    }

    private void EmitZopfliMetablock(int length, bool isLast)
    {
        long start = _streamPos;
        long end = start + length;
        int saved0 = _distCache[0], saved1 = _distCache[1], saved2 = _distCache[2], saved3 = _distCache[3];
        int savedPushed = _distPushed;
        long startBit = _writer.BitPosition;
        ZopfliParser z = _zopfli!;
        _numCommands = 0;

        // Cache entries this encoder did not push may be unknown and must then never be referenced.
        int usable = _coldDistances ? Math.Min(_distPushed, 4) : 4;
        for (int k = usable; k < 4; k++) _distCache[k] = int.MaxValue / 2;
        PrepareDistanceCandidates();
        z.StreamOffset = _streamOffset;
        if (!_historyIndexed) IndexHistory();
        if (start == 0 && _dictLength > 0)
        {
            // Make the prefix dictionary findable (its last 127 positions are stored by the stitch below).
            // The last 127 dictionary positions belong to the stitch below: storing a position twice would
            // re-root its bucket out of order and cut the tree.
            long dictStoreEnd = Math.Min(Math.Min(0, end - BinaryTreeHasher.MaxTreeCompLength + 1), -(BinaryTreeHasher.MaxTreeCompLength - 1));
            for (long i = -_dictLength; i < dictStoreEnd; ++i) z.Hasher.Store(_buf, _bufBase, i, Math.Min(_maxBackward, i - _matchStart));
        }
        int chunk = 1 << Math.Min(18, Math.Max(16, _windowBits));
        int lastInsertLen = 0;
        for (long p = start; p < end; p += chunk)
        {
            int n = (int)Math.Min(chunk, end - p);
            StitchHasher(p, end);
            lastInsertLen = z.Parse(_buf, _bufBase, p, n, _maxBackward, _matchStart, _concatenable ? 0 : _dictLength, !_concatenable, _distCache, lastInsertLen, this);
        }
        if (lastInsertLen > 0) AddZopfliCommand(Index(end - lastInsertLen), lastInsertLen, 0, 0, 0, 0, false);

        StoreSplitMetablock(start, end, length, isLast, saved0, saved1, saved2, saved3, savedPushed, startBit);
    }

    /// <summary>Stores [start, end) with block splitting, context modeling and clustered histograms.</summary>
    private void StoreSplitMetablock(long start, long end, int length, bool isLast, int saved0, int saved1, int saved2, int saved3, int savedPushed, long startBit)
    {
        DistanceParams orig = DistanceParams.Create(0, 0, _largeWindow);
        DistanceParams dist = MetaBlockBuilder.ChooseDistanceParams(_commands, _numCommands, orig, _largeWindow);
        int startIdx = Index(start);
        int contextMode = MetaBlockBuilder.ChooseContextMode(_buf, startIdx, length);
        // The decoder's context bytes at the start of the stream are zero (the prefix dictionary does not count).
        byte prev1 = start >= 1 ? _buf[startIdx - 1] : (byte)0;
        byte prev2 = start >= 2 ? _buf[startIdx - 2] : (byte)0;
        // A concatenable fragment cannot know the bytes before it: no literal context modeling.
        bool contextModeling = !_concatenable;
        MetaBlockBuilder.Build(_buf, startIdx, prev1, prev2, _commands, _numCommands, contextMode, contextModeling, dist, _quality >= 11 ? 10 : 3, _mb!);
        MetaBlockBuilder.OptimizeHistograms(dist.AlphabetSizeLimit, _mb!);

        StoreCompressedMetaBlockHeader(isLast, length);
        MetaBlockBuilder.Store(_buf, startIdx, prev1, prev2, dist, contextMode, _commands, _numCommands, _mb!, _writer);
        if (isLast) _writer.JumpToByteBoundary();

        long compressedBits = _writer.BitPosition - startBit;
        if ((compressedBits + 7) / 8 > length + 4 && length <= Constants.MaxMetablockSize)
        {
            _writer.Truncate(startBit);
            StoreUncompressedMetaBlock(_buf.AsSpan(startIdx, length), isLast);
            _distCache[0] = saved0; _distCache[1] = saved1; _distCache[2] = saved2; _distCache[3] = saved3;
            PrepareDistanceCandidates();
            _distPushed = savedPushed;
        }
        _streamPos = end;
    }
}
