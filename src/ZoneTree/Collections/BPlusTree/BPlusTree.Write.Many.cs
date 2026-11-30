using ZoneTree.Comparers;
using ZoneTree.Core;
using ZoneTree.Exceptions;
using ZoneTree.Options;

namespace ZoneTree.Collections;

public sealed partial class BPlusTree<TKey, TValue>
{
  /// <summary>
  /// The keys a leaf holds: from the lower bound, inclusive, to the upper bound, exclusive.
  /// A missing bound is open.
  /// </summary>
  struct LeafRange
  {
    public TKey Lower;
    public TKey Upper;
    public bool HasLower;
    public bool HasUpper;

    public readonly bool Contains(IRefComparer<TKey> comparer, in TKey key) =>
        (!HasLower || comparer.Compare(in key, in Lower) >= 0) &&
        (!HasUpper || comparer.Compare(in key, in Upper) < 0);
  }

  /// <summary>
  /// Upserts the keys from the position on, in order, as <see cref="Upsert(in TKey, in TValue, out long)"/>
  /// would one by one, and stores their operation indexes. The position advances past each written key,
  /// so after a failure it is the key that failed.
  /// </summary>
  /// <remarks>
  /// Consecutive keys of one leaf are written under one acquisition of its lock. So writers of nearby keys,
  /// such as ascending keys or keys sorted in a batch, take a leaf once per run of keys rather than once per key.
  /// A key belongs to a leaf by the leaf's range, which the search finds in the separators that lead to it. A leaf
  /// with room is current, and the range of a current leaf never changes: splits replace a full leaf and leave it
  /// as it was, and leaves never merge.
  /// </remarks>
  public void UpsertMany(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values, Span<long> opIndexes, ref int position)
  {
    if (keys.Length != values.Length || keys.Length > opIndexes.Length)
      throw new ArgumentException("The keys, values and operation indexes differ in length.");
    if (IsReadOnly)
      throw new BPlusTreeIsReadOnlyException();
    while (position < keys.Length)
    {
      LeafRange range = default;
      var leaf = HasNodeLocks ? TryLockLeafWithRange(in keys[position], out range) : null;
      if (leaf == null)
      {
        Upsert(in keys[position], in values[position], out opIndexes[position]);
        ++position;
        continue;
      }
      UpsertRun(leaf, in range, keys, values, opIndexes, ref position);
    }
  }

  /// <summary>
  /// Finds the leaf of a key and its range, and locks it, like <see cref="TryLockLeafWithRoom"/>.
  /// </summary>
  /// <returns>The locked leaf, or null if it is full.</returns>
  LeafNode TryLockLeafWithRange(in TKey key, out LeafRange range)
  {
    var last = TryLockLastLeaf(in key);
    if (last != null)
    {
      // The last leaf holds every key from its range's lower bound, which is at most its first key.
      range = new LeafRange { Lower = last.Keys[0], HasLower = true };
      return last;
    }
    var leaf = FindLeaf(in key, out range);
    leaf.WriteLock();
    if (!leaf.IsFull)
      return leaf;
    leaf.WriteUnlock();
    return null;
  }

  /// <summary>
  /// Finds the leaf of a key like <see cref="FindLeaf(in TKey)"/>, and the range of keys the separators on the
  /// way give it. Each node's separators are read at a version it was unchanged at, and a node keeps the range
  /// it was created with, so the range is the leaf's while the leaf is current.
  /// </summary>
  LeafNode FindLeaf(in TKey key, out LeafRange range)
  {
    range = default;
    var node = Root;
    var spinWait = new SpinWait();
    while (node is not LeafNode)
    {
      var version = node.Version;
      if ((version & 1) != 0)
      {
        spinWait.SpinOnce();
        continue;
      }
      Node child;
      TKey lower = default, upper = default;
      bool hasLower, hasUpper;
      try
      {
        var found = node.TryGetPosition(Comparer, in key, out var position);
        // With an exact match, continue with the right child, so a separator is its lower bound.
        var index = found ? position + 1 : position;
        child = node.Children[index];
        hasLower = index > 0;
        if (hasLower)
          lower = node.Keys[index - 1];
        hasUpper = index < node.Length;
        if (hasUpper)
          upper = node.Keys[index];
      }
      catch (Exception) when (!node.IsUnchangedSince(version))
      {
        // The comparer can fail on a key that the concurrent change tore.
        continue;
      }
      if (!node.IsUnchangedSince(version))
        continue;
      // A child's separators are within its parent's, so the deeper bound is the tighter one.
      if (hasLower)
      {
        range.Lower = lower;
        range.HasLower = true;
      }
      if (hasUpper)
      {
        range.Upper = upper;
        range.HasUpper = true;
      }
      node = child;
    }
    return (LeafNode)node;
  }

  /// <summary>
  /// Writes the keys from the position into the locked leaf while they are in its range and it has room,
  /// and unlocks it. Their operation indexes are taken under the lock, like single writes take them, so the
  /// writes of a key are in the order of their operation indexes.
  /// </summary>
  void UpsertRun(LeafNode leaf, in LeafRange range, ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values,
      Span<long> opIndexes, ref int position)
  {
    var added = 0;
    try
    {
      var start = position;
      var end = RunEnd(leaf, in range, keys, start);
      // The run's ids are taken at once when the provider can.
      var provider = OpIndexProvider as IncrementalIdProvider;
      var firstOpIndex = provider?.NextIds(end - start) ?? 0;
      for (var i = start; i < end; ++i)
      {
        ref readonly var key = ref keys[i];
        var found = leaf.TryGetPosition(Comparer, in key, out var index);
        opIndexes[i] = provider == null ? OpIndexProvider.NextId() : firstOpIndex + (i - start);
        if (found)
          leaf.Update(index, in key, in values[i]);
        else
        {
          leaf.Insert(index, in key, in values[i]);
          ++added;
        }
        position = i + 1;
      }
    }
    finally
    {
      if (added > 0)
        Interlocked.Add(ref _length, added);
      leaf.WriteUnlock();
    }
  }

  /// <summary>
  /// The end of the run of keys from the start that the locked leaf takes: the run ends before a key out of
  /// the leaf's range, and where the leaf could be full.
  /// </summary>
  int RunEnd(LeafNode leaf, in LeafRange range, ReadOnlySpan<TKey> keys, int start)
  {
    var room = leaf.Keys.Length - leaf.Length;
    var end = start + 1;
    try
    {
      while (end < keys.Length && end - start < room && range.Contains(Comparer, in keys[end]))
        ++end;
    }
    catch (Exception)
    {
      // The run ends before the key, whose own write reports the failure of the comparer.
    }
    return end;
  }

  /// <summary>
  /// Marks the keys from the position on deleted, in order, as <see cref="AddOrUpdate"/> would one by one with
  /// the marker as both its adder and its updater: a stored value is marked, and a missing key is added with a
  /// marked default value. Stores the values written and their operation indexes. The position advances like
  /// <see cref="UpsertMany"/>'s, and consecutive keys of one leaf are written under one acquisition of its lock.
  /// </summary>
  /// <param name="keys">The keys to delete.</param>
  /// <param name="values">Receives the value written for each key.</param>
  /// <param name="opIndexes">Receives the operation index of each write.</param>
  /// <param name="position">The first key to write; on return, the key after the last written.</param>
  /// <param name="markDeleted">Marks a value deleted.</param>
  public void DeleteMany(ReadOnlySpan<TKey> keys, Span<TValue> values, Span<long> opIndexes, ref int position,
      MarkValueDeletedDelegate<TValue> markDeleted)
  {
    if (keys.Length > values.Length || keys.Length > opIndexes.Length)
      throw new ArgumentException("The keys, values and operation indexes differ in length.");
    if (IsReadOnly)
      throw new BPlusTreeIsReadOnlyException();
    while (position < keys.Length)
    {
      LeafRange range = default;
      var leaf = HasNodeLocks ? TryLockLeafWithRange(in keys[position], out range) : null;
      if (leaf == null)
      {
        TValue written = default;
        AddOrUpdate(in keys[position],
            (ref TValue x) => { markDeleted(ref x); written = x; },
            (ref TValue x) => { markDeleted(ref x); written = x; },
            out opIndexes[position]);
        values[position] = written;
        ++position;
        continue;
      }
      DeleteRun(leaf, in range, keys, values, opIndexes, ref position, markDeleted);
    }
  }

  /// <summary>
  /// Marks the keys from the position deleted in the locked leaf, like <see cref="UpsertRun"/> writes them,
  /// and unlocks it. A stored value is marked in a copy, since readers do not lock the leaf.
  /// </summary>
  void DeleteRun(LeafNode leaf, in LeafRange range, ReadOnlySpan<TKey> keys, Span<TValue> values,
      Span<long> opIndexes, ref int position, MarkValueDeletedDelegate<TValue> markDeleted)
  {
    var added = 0;
    try
    {
      var start = position;
      var end = RunEnd(leaf, in range, keys, start);
      var provider = OpIndexProvider as IncrementalIdProvider;
      var firstOpIndex = provider?.NextIds(end - start) ?? 0;
      for (var i = start; i < end; ++i)
      {
        ref readonly var key = ref keys[i];
        var found = leaf.TryGetPosition(Comparer, in key, out var index);
        var value = found ? leaf.Values[index] : default;
        markDeleted(ref value);
        opIndexes[i] = provider == null ? OpIndexProvider.NextId() : firstOpIndex + (i - start);
        if (found)
          leaf.UpdateValue(index, in value);
        else
        {
          leaf.Insert(index, in key, in value);
          ++added;
        }
        values[i] = value;
        position = i + 1;
      }
    }
    finally
    {
      if (added > 0)
        Interlocked.Add(ref _length, added);
      leaf.WriteUnlock();
    }
  }
}
