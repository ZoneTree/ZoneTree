using System.Numerics;
using System.Runtime.ExceptionServices;

namespace ZoneTree.Transactional.Conflicts;

/// <summary>
/// The keys a transaction read or wrote. Adding is a list append; duplicates are
/// removed only when the list doubles and when the keys are taken. Ordered, distinct
/// keys need no compaction or sorting, so collecting them takes linear work.
/// </summary>
/// <remarks>
/// The keys are sorted in a copy. A sort can lose an element when the comparer throws,
/// and a rollback reads the list to find every key the transaction wrote. A large
/// list is sorted on several threads, because its sort holds a commit or the writes
/// of the transaction while it runs.
/// </remarks>
internal sealed class KeyList<TKey>
{
  /// <summary>
  /// The fewest keys a thread sorts. A list of twice as many keys or more is sorted
  /// on several threads.
  /// </summary>
  internal const int MinimumRunLength = 1 << 15;

  readonly IComparer<TKey> Comparer;

  List<TKey> Keys = new();

  int CompactionThreshold = 64;

  // A negative value means a duplicate or an out-of-order key was found.
  // Otherwise only the suffix added since the last check needs comparing.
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
    {
      if (!AreKeysOrdered())
      {
        Keys = new List<TKey>(SortDistinct());
        OrderedPrefixLength = Keys.Count;
      }
      CompactionThreshold = Math.Max(64, Keys.Count * 2);
    }
  }

  /// <summary>
  /// Returns the distinct keys in ascending order.
  /// </summary>
  public TKey[] ToDistinctArray() => AreKeysOrdered() ? Keys.ToArray() : SortDistinct();

  bool AreKeysOrdered()
  {
    if (OrderedPrefixLength < 0)
      return false;
    for (var i = Math.Max(1, OrderedPrefixLength); i < Keys.Count; ++i)
    {
      if (Comparer.Compare(Keys[i - 1], Keys[i]) >= 0)
      {
        OrderedPrefixLength = -1;
        return false;
      }
    }
    OrderedPrefixLength = Keys.Count;
    return true;
  }

  /// <summary>
  /// Returns a sorted copy of the keys without duplicates.
  /// </summary>
  TKey[] SortDistinct()
  {
    var keys = Sort(Keys.ToArray());
    var length = Math.Min(keys.Length, 1);
    for (var i = 1; i < keys.Length; ++i)
    {
      if (Comparer.Compare(keys[length - 1], keys[i]) != 0)
        keys[length++] = keys[i];
    }
    Array.Resize(ref keys, length);
    return keys;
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
    try
    {
      while (i < middle && j < end)
        target[k++] = Comparer.Compare(source[j], source[i]) < 0 ? source[j++] : source[i++];
    }
    catch (Exception e)
    {
      // Array.Sort reports a failed comparison this way too.
      throw new InvalidOperationException("Failed to compare two keys.", e);
    }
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
