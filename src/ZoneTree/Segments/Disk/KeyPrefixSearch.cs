using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using ZoneTree.Comparers;

namespace ZoneTree.Segments.Disk;

/// <summary>
/// Branch-free binary searches over sorted key prefixes.
/// </summary>
internal static class KeyPrefixSearch
{
  /// <summary>
  /// The most cache lines <see cref="Prefetch"/> requests.
  /// </summary>
  const int MaximumPrefetchLines = 32;

  /// <summary>
  /// Requests the cache lines of a small range at once, so a search of a range that is
  /// not cached waits for one memory access instead of one per probe.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static unsafe void Prefetch(KeyPrefix[] prefixes, int start, int end)
  {
    var bytes = (end - start) * sizeof(KeyPrefix);
    if (!Sse.IsSupported || bytes <= 0 || bytes > MaximumPrefetchLines * 64)
      return;
    // A prefetch never faults, so an address the GC moves only wastes the hint.
    var address = (byte*)Unsafe.AsPointer(ref prefixes[start]);
    for (var offset = 0; offset < bytes; offset += 64)
      Sse.Prefetch0(address + offset);
  }

  /// <summary>
  /// Returns the first position in [start, end) whose prefix is at least the given one, or end.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int LowerBound(KeyPrefix[] prefixes, int start, int end, in KeyPrefix prefix)
      => Search(prefixes, start, end, prefix.High, prefix.Low, 0);

  /// <summary>
  /// Returns the first position in [start, end) whose prefix is greater than the given one, or end.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int UpperBound(KeyPrefix[] prefixes, int start, int end, in KeyPrefix prefix)
      => Search(prefixes, start, end, prefix.High, prefix.Low, 1);

  /// <summary>
  /// Returns the first position in [start, end) whose prefix sorts at or after the given
  /// one: not below it when orEqual is 0, above it when orEqual is 1. The loop has no
  /// data-dependent branch, so random searches do not mispredict.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static int Search(KeyPrefix[] prefixes, int start, int end, ulong high, ulong low, int orEqual)
  {
    var n = end - start;
    if (n <= 0)
      return start;
    // Checks the range once; the loop reads inside it.
    _ = prefixes[end - 1];
    ref var first = ref prefixes[start];
    var position = 0;
    while (n > 1)
    {
      var half = n >> 1;
      position += half & -IsBefore(in Unsafe.Add(ref first, position + half), high, low, orEqual);
      n -= half;
    }
    return start + position + IsBefore(in Unsafe.Add(ref first, position), high, low, orEqual);
  }

  /// <summary>
  /// 1 when the candidate sorts before the position searched for, else 0.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static int IsBefore(in KeyPrefix candidate, ulong high, ulong low, int orEqual)
  {
    var before = candidate.High < high |
        (candidate.High == high & (candidate.Low < low | (candidate.Low == low & orEqual != 0)));
    return Unsafe.As<bool, byte>(ref before);
  }
}
