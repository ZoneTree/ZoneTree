using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace ZoneTree.Transactional.Conflicts;

/// <summary>
/// The keys a transaction read or wrote. Remove duplicates when the list has
/// doubled or when the keys are taken. Ordered, distinct keys need just one
/// comparison per append after the first key.
/// </summary>
/// <remarks>
/// Compaction keeps an increasing subsequence in the list and sorts only the
/// remaining keys. A commit takes a copy, so rollback can still find every key.
/// </remarks>
internal sealed class KeyList<TKey>
{
  /// <summary>
  /// The fewest keys a thread sorts in a parallel sort of the unordered tail.
  /// </summary>
  internal const int MinimumRunLength = 1 << 13;

  const int MinimumCompactionSize = 64;

  readonly IComparer<TKey> Comparer;

  readonly List<TKey> Keys = new();

  int CompactionThreshold = MinimumCompactionSize;

  // Only the keys added since the last compaction need checking.
  int OrderedPrefixLength;

  public KeyList(IComparer<TKey> comparer)
  {
    Comparer = comparer;
  }

  public List<TKey> Items => Keys;

  public void Add(in TKey key)
  {
    Keys.Add(key);
    if (Keys.Count >= CompactionThreshold)
      Compact();
  }

  /// <summary>
  /// Copies a batch in any order, checking for compaction once after the append.
  /// </summary>
  public void AddRange(ReadOnlySpan<TKey> keys)
  {
#if NET8_0_OR_GREATER
    Keys.AddRange(keys);
#else
    Keys.EnsureCapacity(checked(Keys.Count + keys.Length));
    foreach (ref readonly var key in keys)
      Keys.Add(key);
#endif
    if (Keys.Count >= CompactionThreshold)
      Compact();
  }

  /// <summary>
  /// Returns the distinct keys in ascending order.
  /// </summary>
  public TKey[] ToDistinctArray()
  {
    Compact();
    return Keys.ToArray();
  }

  void Compact()
  {
    var keys = CollectionsMarshal.AsSpan(Keys);
    for (var i = Math.Max(1, OrderedPrefixLength); i < keys.Length; ++i)
    {
      if (Comparer.Compare(keys[i - 1], keys[i]) >= 0)
      {
        CompactUnordered(keys, i);
        break;
      }
    }
    OrderedPrefixLength = Keys.Count;
    CompactionThreshold = Keys.Count > int.MaxValue / 2
        ? int.MaxValue : Math.Max(MinimumCompactionSize, Keys.Count * 2);
  }

  void CompactUnordered(Span<TKey> keys, int prefix)
  {
    // A small list costs less to sort in place than to allocate a merge buffer.
    if (keys.Length <= MinimumCompactionSize)
    {
      keys.Sort(Comparer);
      var count = Deduplicate(keys);
      Keys.RemoveRange(count, keys.Length - count);
      return;
    }
    // Keep extending the strictly increasing prefix. The keys we pass over
    // stay in [prefix, i), so a stray key between batches can end up alone
    // in the tail even when both batches are large.
    for (var i = prefix + 1; i < keys.Length; ++i)
    {
      if (Comparer.Compare(keys[prefix - 1], keys[i]) < 0)
      {
        (keys[prefix], keys[i]) = (keys[i], keys[prefix]);
        ++prefix;
      }
    }
    // The tail can itself be an ordered batch below the preceding keys.
    var tail = keys[prefix..].ToArray();
    for (var i = 1; i < tail.Length; ++i)
    {
      if (Comparer.Compare(tail[i - 1], tail[i]) > 0)
      {
        tail = Sort(tail);
        break;
      }
    }
    var distinct = Deduplicate(tail);
    MergeDistinct(keys, prefix, tail.AsSpan(0, distinct));
  }

  int Deduplicate(Span<TKey> sorted)
  {
    var length = 1;
    for (var i = 1; i < sorted.Length; ++i)
    {
      if (Comparer.Compare(sorted[i - 1], sorted[i]) == 0)
        continue;
      if (length != i)
        sorted[length] = sorted[i];
      ++length;
    }
    return length;
  }

  // Merge backwards so the output cannot overwrite an unread key. Duplicates
  // leave a single gap between the untouched prefix and the merged suffix.
  void MergeDistinct(Span<TKey> keys, int left, ReadOnlySpan<TKey> right)
  {
    int write = keys.Length, j = right.Length;
    while (left > 0 && j > 0)
    {
      var order = Comparer.Compare(keys[left - 1], right[j - 1]);
      if (order >= 0)
      {
        keys[--write] = keys[--left];
        if (order == 0)
          --j;
      }
      else
        keys[--write] = right[--j];
    }
    write -= j;
    right[..j].CopyTo(keys[write..]);
    Keys.RemoveRange(left, write - left);
  }

  /// <summary>
  /// Sorts the keys, and returns them sorted: in the given array, or in a new one.
  /// A large array is sorted in runs, one per thread, which then merge pairwise.
  /// </summary>
  TKey[] Sort(TKey[] keys)
  {
    var runCount = Math.Min(Environment.ProcessorCount, keys.Length / MinimumRunLength);
    if (runCount < 2)
    {
      Array.Sort(keys, Comparer);
      return keys;
    }
    // Merging pairwise needs a power of two runs.
    runCount = 1 << BitOperations.Log2((uint)runCount);
    var bounds = new int[runCount + 1];
    for (var i = 0; i <= runCount; ++i)
      bounds[i] = (int)((long)keys.Length * i / runCount);
    RunInParallel(runCount, i => Array.Sort(keys, bounds[i], bounds[i + 1] - bounds[i], Comparer));
    var source = keys;
    var target = new TKey[keys.Length];
    for (var width = 1; width < runCount; width *= 2)
    {
      var (from, to, runs) = (source, target, width);
      RunInParallel(runCount / (2 * runs), j =>
          Merge(from, bounds[2 * j * runs], bounds[(2 * j + 1) * runs], bounds[(2 * j + 2) * runs], to));
      (source, target) = (target, source);
    }
    return source;
  }

  /// <summary>
  /// Merges two adjacent sorted ranges of the source, [start, middle) and [middle, end),
  /// into the same positions of the target.
  /// </summary>
  void Merge(TKey[] source, int start, int middle, int end, TKey[] target)
  {
    var (i, j, k) = (start, middle, start);
    while (i < middle && j < end)
      target[k++] = Comparer.Compare(source[j], source[i]) < 0 ? source[j++] : source[i++];
    Array.Copy(source, i, target, k, middle - i);
    Array.Copy(source, j, target, k + middle - i, end - j);
  }

  /// <summary>
  /// Runs the body for 0 to count - 1 on several threads, the calling thread included,
  /// so it completes even when the thread pool is busy. Throws the first failure as it is.
  /// </summary>
  static void RunInParallel(int count, Action<int> body)
  {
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
