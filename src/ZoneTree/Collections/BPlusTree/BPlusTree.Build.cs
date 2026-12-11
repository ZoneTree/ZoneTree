using System.Runtime.ExceptionServices;
using ZoneTree.Core;
using ZoneTree.Exceptions;
using ZoneTree.Options;

namespace ZoneTree.Collections;

public sealed partial class BPlusTree<TKey, TValue>
{
  /// <summary>
  /// The fewest leaves a thread builds.
  /// </summary>
  const int MinimumLeavesPerBuildTask = 256;

  /// <summary>
  /// Fills the empty tree with records given in write order, as upserting them in order would:
  /// each key holds the value of its last write. The records are sorted by key, and the tree
  /// is built from the bottom up. It takes an operation index for each record given.
  /// </summary>
  /// <remarks>
  /// The caller ensures that no other thread uses the tree during the build.
  /// </remarks>
  /// <param name="keys">The keys in write order.</param>
  /// <param name="values">The values in write order.</param>
  /// <param name="isSkipped">Leaves out a key whose last write it matches. Null keeps every key.</param>
  /// <returns>The number of records the tree holds.</returns>
  public int BuildFromRecords(
      IReadOnlyList<TKey> keys,
      IReadOnlyList<TValue> values,
      IsDeletedDelegate<TKey, TValue> isSkipped = null)
  {
    ArgumentNullException.ThrowIfNull(keys);
    ArgumentNullException.ThrowIfNull(values);
    ThrowIfNotBuildable();
    var count = LastWriteSorter<TKey, TValue>.Sort(
        keys, values, Comparer, isSkipped, out var sortedKeys, out var sortedValues);
    Build(sortedKeys, sortedValues, count, false);
    TakeOpIndexes(keys.Count);
    return count;
  }

  /// <summary>
  /// Fills the empty tree with the first records of the arrays, whose keys ascend strictly,
  /// as upserting them in order would. It takes an operation index for each record.
  /// </summary>
  /// <remarks>
  /// The caller ensures that no other thread uses the tree during the build.
  /// The tree takes the records, so the arrays are not referenced afterwards.
  /// </remarks>
  /// <exception cref="ArgumentException">The keys do not ascend strictly.</exception>
  public void BuildFromSorted(TKey[] keys, TValue[] values, int count)
  {
    BuildFromSorted(keys, values, count, true);
  }

  /// <summary>
  /// <see cref="BuildFromSorted(TKey[], TValue[], int)"/> for a caller that sorted the keys itself,
  /// which can skip the check of their order.
  /// </summary>
  internal void BuildFromSorted(TKey[] keys, TValue[] values, int count, bool validateOrder)
  {
    ArgumentNullException.ThrowIfNull(keys);
    ArgumentNullException.ThrowIfNull(values);
    if (count < 0 || count > keys.Length || count > values.Length)
      throw new ArgumentOutOfRangeException(nameof(count), count, "The arrays hold fewer records.");
    ThrowIfNotBuildable();
    Build(keys, values, count, validateOrder);
    TakeOpIndexes(count);
  }

  void ThrowIfNotBuildable()
  {
    if (IsReadOnly)
      throw new BPlusTreeIsReadOnlyException();
    if (Root is not LeafNode root || root.Length != 0)
      throw new InvalidOperationException("Only an empty B+Tree can be built.");
  }

  void TakeOpIndexes(int count)
  {
    if (count == 0)
      return;
    if (OpIndexProvider is IncrementalIdProvider provider)
    {
      provider.NextIds(count);
      return;
    }
    for (var i = 0; i < count; ++i)
      OpIndexProvider.NextId();
  }

  /// <summary>
  /// The records or child separators a built node gets: three quarters of its capacity.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A full node splits on the next write into it, and a split allocates two nodes and copies the
  /// full one. Writes after a recovery that land between the recovered keys would split nearly every
  /// leaf of a tree built full, at once. Random writes keep the leaves of a B+tree about 69% full
  /// (ln 2) on average, so a built leaf starts near that state and takes a quarter of its capacity,
  /// 32 records for the default size, before it splits. Writes after the last key go to the last
  /// leaf, which splits before its last key, so ascending writes fill new leaves whatever the fill.
  /// </para>
  /// <para>
  /// A tree that upserts the same records one by one is about as full: ascending keys fill its
  /// leaves, and random ones leave them 69% full. The inner nodes get the same room, because each
  /// leaf split adds a separator to its parent. A node of up to 3 keys is filled.
  /// </para>
  /// </remarks>
  static int GetBuildFill(int capacity) => capacity - capacity / 4;

  /// <summary>
  /// Builds the tree from the bottom up: the leaves from the sorted records, then each level of
  /// inner nodes from the first keys of the level below, until one node, the root, is left.
  /// </summary>
  /// <remarks>
  /// Each level is split evenly into as few nodes as hold it at the build fill, so the nodes of a
  /// level differ in size by one at most, and an inner node has at least two children. The new nodes are published after they are linked, and their versions are
  /// those of new nodes. The tree then holds the state that splits and searches rely on: every
  /// key of a child is at or after the separator before it and before the separator after it,
  /// the leaves link in key order in both directions, and the last leaf is linked to a parent.
  /// </remarks>
  void Build(TKey[] keys, TValue[] values, int count, bool validateOrder)
  {
    if (count == 0)
      return;
    var leafFill = GetBuildFill(LeafSize);
    var leafCount = (int)(((long)count + leafFill - 1) / leafFill);
    var leaves = new Node[leafCount];
    var leafFirstKeys = new TKey[leafCount];
    var taskCount = Math.Clamp(leafCount / MinimumLeavesPerBuildTask, 1, Environment.ProcessorCount);
    RunBuildTasks(taskCount, task =>
    {
      var first = (int)((long)leafCount * task / taskCount);
      var last = (int)((long)leafCount * (task + 1) / taskCount);
      for (var i = first; i < last; ++i)
      {
        var start = (int)((long)count * i / leafCount);
        var end = (int)((long)count * (i + 1) / leafCount);
        var length = end - start;
        if (validateOrder)
          ValidateOrder(keys, start == 0 ? 0 : start - 1, end);
        var leaf = new LeafNode(GetNodeLocker(), LeafSize);
        Array.Copy(keys, start, leaf.Keys, 0, length);
        Array.Copy(values, start, leaf.Values, 0, length);
        leaf.Length = length;
        leaves[i] = leaf;
        leafFirstKeys[i] = keys[start];
      }
    });

    for (var i = 1; i < leafCount; ++i)
    {
      var left = (LeafNode)leaves[i - 1];
      var right = (LeafNode)leaves[i];
      left.Next = right;
      right.Previous = left;
    }

    var level = leaves;
    var firstKeys = leafFirstKeys;
    var childFill = GetBuildFill(NodeSize) + 1;
    while (level.Length > 1)
    {
      var childCount = level.Length;
      var nodeCount = (childCount + childFill - 1) / childFill;
      var parents = new Node[nodeCount];
      var parentFirstKeys = new TKey[nodeCount];
      for (var i = 0; i < nodeCount; ++i)
      {
        var start = (int)((long)childCount * i / nodeCount);
        var end = (int)((long)childCount * (i + 1) / nodeCount);
        var node = new Node(GetNodeLocker(), NodeSize);
        Array.Copy(level, start, node.Children, 0, end - start);
        // The separator before a child is the first key under it.
        Array.Copy(firstKeys, start + 1, node.Keys, 0, end - start - 1);
        node.Length = end - start - 1;
        parents[i] = node;
        parentFirstKeys[i] = firstKeys[start];
      }
      level = parents;
      firstKeys = parentFirstKeys;
    }

    FirstLeafNode = (LeafNode)leaves[0];
    LastLeafNode = (LeafNode)leaves[^1];
    LastLinkedLeafNode = LastLeafNode;
    _length = count;
    Root = level[0];
  }

  void ValidateOrder(TKey[] keys, int start, int end)
  {
    for (var i = start + 1; i < end; ++i)
    {
      if (Comparer.Compare(in keys[i - 1], in keys[i]) >= 0)
        throw new ArgumentException($"The keys do not ascend strictly at position {i}.", nameof(keys));
    }
  }

  static void RunBuildTasks(int count, Action<int> body)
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
