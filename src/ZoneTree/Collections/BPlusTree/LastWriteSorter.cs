using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using ZoneTree.Comparers;
using ZoneTree.Options;

namespace ZoneTree.Collections;

/// <summary>
/// Sorts records given in write order by key, and keeps the last write of each key.
/// </summary>
/// <remarks>
/// <para>
/// Each record is sorted with its position, which breaks ties between equal keys. The order is total,
/// so any sort gives the same result, and the last write of a key is the last of its equal keys.
/// </para>
/// <para>
/// A large input is sorted in runs, one per thread, which then merge pairwise. Each merge is split
/// by its output into pieces that merge independently, so every level of merges runs on all threads.
/// A run that is already sorted, as ascending writes are, is not sorted again, and a merge of
/// ordered runs copies them.
/// </para>
/// </remarks>
internal static class LastWriteSorter<TKey, TValue>
{
  /// <summary>
  /// The fewest records a thread sorts. An input of twice as many records or more is sorted
  /// on several threads.
  /// </summary>
  internal const int MinimumRunLength = 1 << 14;

  struct Entry
  {
    public TKey Key;

    public int Index;
  }

  readonly struct EntryComparer : IComparer<Entry>
  {
    readonly IRefComparer<TKey> Comparer;

    public EntryComparer(IRefComparer<TKey> comparer) => Comparer = comparer;

    public int Compare(Entry x, Entry y)
    {
      var result = Comparer.Compare(in x.Key, in y.Key);
      return result != 0 ? result : x.Index.CompareTo(y.Index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Less(in Entry x, in Entry y)
    {
      var result = Comparer.Compare(in x.Key, in y.Key);
      return result < 0 || result == 0 && x.Index < y.Index;
    }
  }

  /// <summary>
  /// Sorts the records by key and keeps the last write of each key, as upserting the records
  /// in order would leave them.
  /// </summary>
  /// <param name="keys">The keys in write order.</param>
  /// <param name="values">The values in write order.</param>
  /// <param name="comparer">The key comparer.</param>
  /// <param name="isSkipped">Drops a key whose last write it matches. Null keeps every key.</param>
  /// <param name="sortedKeys">Receives the kept keys in ascending order.</param>
  /// <param name="sortedValues">Receives the values of the kept keys.</param>
  /// <returns>The number of kept keys, which is the length of the arrays.</returns>
  public static int Sort(
      IReadOnlyList<TKey> keys,
      IReadOnlyList<TValue> values,
      IRefComparer<TKey> comparer,
      IsDeletedDelegate<TKey, TValue> isSkipped,
      out TKey[] sortedKeys,
      out TValue[] sortedValues)
  {
    var n = keys.Count;
    if (values.Count != n)
      throw new ArgumentException("The keys and values differ in length.");
    keys = AsSpanSource(keys);
    values = AsSpanSource(values);
    var entryComparer = new EntryComparer(comparer);

    var runCount = GetRunCount(n);
    var runBounds = GetBounds(n, runCount);
    var entries = new Entry[n];
    RunInParallel(runCount, run =>
    {
      var start = runBounds[run];
      var end = runBounds[run + 1];
      var source = AsSpan(keys);
      for (var i = start; i < end; ++i)
        entries[i] = new Entry { Key = source[i], Index = i };
      SortRun(entries.AsSpan(start, end - start), entryComparer);
    });

    var sorted = runCount < 2 ? entries : MergeRuns(entries, runBounds, runCount, entryComparer);
    return TakeLastWrites(sorted, values, comparer, isSkipped, runCount, out sortedKeys, out sortedValues);
  }

  /// <summary>
  /// Returns the number of runs, a power of two, so the runs merge pairwise.
  /// </summary>
  static int GetRunCount(int n)
  {
    var runCount = Math.Min(Environment.ProcessorCount, n / MinimumRunLength);
    return runCount < 2 ? 1 : 1 << BitOperations.Log2((uint)runCount);
  }

  static int[] GetBounds(int n, int count)
  {
    var bounds = new int[count + 1];
    for (var i = 0; i <= count; ++i)
      bounds[i] = (int)((long)n * i / count);
    return bounds;
  }

  static void SortRun(Span<Entry> run, EntryComparer comparer)
  {
    // The positions ascend in a run, so it is sorted when its keys do not descend.
    for (var i = 1; i < run.Length; ++i)
    {
      if (comparer.Less(in run[i], in run[i - 1]))
      {
        run.Sort(comparer);
        return;
      }
    }
  }

  /// <summary>
  /// Merges the sorted runs pairwise until one is left, and returns the array that holds it.
  /// </summary>
  static Entry[] MergeRuns(Entry[] entries, int[] runBounds, int runCount, EntryComparer comparer)
  {
    var source = entries;
    var target = new Entry[entries.Length];
    for (var width = 1; width < runCount; width *= 2)
    {
      var pairCount = runCount / (2 * width);
      // Every level has as many pieces as there are runs, one per thread.
      var piecesPerPair = runCount / pairCount;
      var (from, to, runs) = (source, target, width);
      RunInParallel(pairCount * piecesPerPair, task =>
      {
        var pair = task / piecesPerPair;
        MergePiece(from, to,
            runBounds[2 * pair * runs],
            runBounds[(2 * pair + 1) * runs],
            runBounds[(2 * pair + 2) * runs],
            task % piecesPerPair, piecesPerPair, comparer);
      });
      (source, target) = (target, source);
    }
    return source;
  }

  /// <summary>
  /// Merges a piece of the two adjacent sorted ranges [start, middle) and [middle, end) of the
  /// source into the same positions of the target. The pieces split the merged output evenly,
  /// and each finds the parts of the two ranges that make up its output by a binary search.
  /// </summary>
  static void MergePiece(Entry[] source, Entry[] target, int start, int middle, int end,
      int piece, int pieceCount, EntryComparer comparer)
  {
    var total = end - start;
    var outputStart = (int)((long)total * piece / pieceCount);
    var outputEnd = (int)((long)total * (piece + 1) / pieceCount);
    var a = start + CoRank(source, start, middle, end, outputStart, comparer);
    var aEnd = start + CoRank(source, start, middle, end, outputEnd, comparer);
    var b = middle + outputStart - (a - start);
    var bEnd = middle + outputEnd - (aEnd - start);
    var o = start + outputStart;
    if (a < aEnd && b < bEnd)
    {
      if (comparer.Less(in source[aEnd - 1], in source[b]))
      {
        Array.Copy(source, a, target, o, aEnd - a);
        Array.Copy(source, b, target, o + aEnd - a, bEnd - b);
        return;
      }
      if (comparer.Less(in source[bEnd - 1], in source[a]))
      {
        Array.Copy(source, b, target, o, bEnd - b);
        Array.Copy(source, a, target, o + bEnd - b, aEnd - a);
        return;
      }
    }
    while (a < aEnd && b < bEnd)
      target[o++] = comparer.Less(in source[b], in source[a]) ? source[b++] : source[a++];
    Array.Copy(source, a, target, o, aEnd - a);
    o += aEnd - a;
    Array.Copy(source, b, target, o, bEnd - b);
  }

  /// <summary>
  /// Returns how many of the first <paramref name="k"/> merged entries come from the left range.
  /// That is the smallest count i whose next left entry follows the last right entry taken,
  /// B[k - i - 1]; the condition holds for every larger count too.
  /// </summary>
  static int CoRank(Entry[] source, int start, int middle, int end, int k, EntryComparer comparer)
  {
    var low = Math.Max(0, k - (end - middle));
    var high = Math.Min(k, middle - start);
    while (low < high)
    {
      // i < high <= the left length, and k - i > k - high >= 0, so both entries exist.
      var i = low + (high - low) / 2;
      if (comparer.Less(in source[start + i], in source[middle + k - i - 1]))
        low = i + 1;
      else
        high = i;
    }
    return low;
  }

  /// <summary>
  /// Keeps the last of each run of equal keys unless it is skipped, and copies the kept keys
  /// and their values into new arrays. The sorted entries are split into chunks that compact
  /// their kept entries in place, then copy them to their offsets in the arrays.
  /// </summary>
  static int TakeLastWrites(
      Entry[] sorted,
      IReadOnlyList<TValue> values,
      IRefComparer<TKey> comparer,
      IsDeletedDelegate<TKey, TValue> isSkipped,
      int chunkCount,
      out TKey[] sortedKeys,
      out TValue[] sortedValues)
  {
    var n = sorted.Length;
    var bounds = GetBounds(n, chunkCount);
    // A chunk compares its last entry with the first of the next chunk, which compacts concurrently.
    var lastIsOverwritten = new bool[chunkCount];
    for (var c = 0; c < chunkCount - 1; ++c)
    {
      var last = bounds[c + 1] - 1;
      lastIsOverwritten[c] = last >= bounds[c] && last + 1 < n &&
          comparer.Compare(in sorted[last].Key, in sorted[last + 1].Key) == 0;
    }

    var counts = new int[chunkCount];
    RunInParallel(chunkCount, c =>
    {
      var start = bounds[c];
      var end = bounds[c + 1];
      var source = AsSpan(values);
      var kept = start;
      // Kept entries move to positions at or before the one read, and the next is read before it changes.
      for (var i = start; i < end; ++i)
      {
        ref var entry = ref sorted[i];
        var isOverwritten = i + 1 < end
            ? comparer.Compare(in entry.Key, in sorted[i + 1].Key) == 0
            : lastIsOverwritten[c];
        if (isOverwritten || isSkipped != null && isSkipped(in entry.Key, in source[entry.Index]))
          continue;
        sorted[kept++] = entry;
      }
      counts[c] = kept - start;
    });

    var offsets = new int[chunkCount];
    var count = 0;
    for (var c = 0; c < chunkCount; ++c)
    {
      offsets[c] = count;
      count += counts[c];
    }
    var keysResult = new TKey[count];
    var valuesResult = new TValue[count];
    RunInParallel(chunkCount, c =>
    {
      var source = AsSpan(values);
      var start = bounds[c];
      var offset = offsets[c];
      for (var i = 0; i < counts[c]; ++i)
      {
        ref var entry = ref sorted[start + i];
        keysResult[offset + i] = entry.Key;
        valuesResult[offset + i] = source[entry.Index];
      }
    });
    sortedKeys = keysResult;
    sortedValues = valuesResult;
    return count;
  }

  /// <summary>
  /// Returns a list whose items <see cref="AsSpan{T}"/> can read as a span: an array or a list.
  /// </summary>
  static IReadOnlyList<T> AsSpanSource<T>(IReadOnlyList<T> list)
      => list is T[] or List<T> ? list : list.ToArray();

  static ReadOnlySpan<T> AsSpan<T>(IReadOnlyList<T> list)
      => list is T[] array ? array : CollectionsMarshal.AsSpan((List<T>)list);

  /// <summary>
  /// Runs the body for 0 to count - 1 on several threads, the calling thread included,
  /// so it completes even when the thread pool is busy. Throws the first failure as it is.
  /// </summary>
  static void RunInParallel(int count, Action<int> body)
  {
    if (count == 1)
    {
      body(0);
      return;
    }
    try
    {
      Parallel.For(0, count, body);
    }
    catch (AggregateException e)
    {
      ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
    }
  }
}
