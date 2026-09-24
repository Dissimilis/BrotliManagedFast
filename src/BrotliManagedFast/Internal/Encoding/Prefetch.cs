using System.Runtime.CompilerServices;
#if NET9_0_OR_GREATER
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace BrotliManagedFast.Internal;

/// <summary>
/// Software prefetch into the first-level cache: SSE's PREFETCHT0 on x64, SVE's PRFB on Arm64. .NET exposes no
/// Arm prefetch outside SVE, so an Arm64 core without SVE goes without.
/// </summary>
internal static class Prefetch
{
#if NET9_0_OR_GREATER
#pragma warning disable SYSLIB5003 // Sve is marked experimental in .NET 10.
    public static bool IsSupported => Sse.IsSupported || Sve.IsSupported;

    /// <summary>Whether the prefetch is SSE's (x86).</summary>
    public static bool IsX86 => Sse.IsSupported;

    /// <summary>Whether the prefetch is SVE's (an Arm64 core with SVE).</summary>
    public static bool IsSve => !Sse.IsSupported && Sve.IsSupported;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void L1(void* address)
    {
        if (Sse.IsSupported) Sse.Prefetch0(address);
        else if (Sve.IsSupported) Sve.Prefetch8Bit(Sve.CreateTrueMaskByte(), address, SvePrefetchType.LoadL1Temporal);
    }
#pragma warning restore SYSLIB5003
#else
    public static bool IsSupported => false;

    public static bool IsX86 => false;

    public static bool IsSve => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void L1(void* address)
    {
    }
#endif
}
