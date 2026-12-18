using ZoneTree.Comparers;

namespace ZoneTree.Collections;

public sealed partial class BPlusTree<TKey, TValue>
{
  /// <summary>
  /// Iterates a copy of a leaf, and moves to other leaves by copying them into the same arrays.
  /// The arrays are kept from leaf to leaf, so moves and seeks allocate only to fit a larger leaf.
  /// </summary>
  public sealed class NodeIterator
  {
    public LeafNode Node { get; private set; }

    /// <summary>
    /// The copied keys of the leaf. Only the first <see cref="Length"/> keys belong to it.
    /// </summary>
    public TKey[] Keys => keys;

    /// <summary>
    /// The copied values of the leaf. Only the first <see cref="Length"/> values belong to it.
    /// </summary>
    public TValue[] Values => values;

    /// <summary>
    /// The number of records copied from the leaf.
    /// </summary>
    public int Length { get; private set; }

    public TKey CurrentKey => keys[CurrentIndex];

    public TValue CurrentValue => values[CurrentIndex];

    public bool HasCurrent => CurrentIndex >= 0 && CurrentIndex < Length;

    /// <summary>
    /// The index of the current record in <see cref="Keys"/> and <see cref="Values"/>.
    /// </summary>
    public int Position => CurrentIndex;

    int CurrentIndex = -1;

    TKey[] keys = Array.Empty<TKey>();

    TValue[] values = Array.Empty<TValue>();

    readonly BPlusTree<TKey, TValue> Tree;

    public NodeIterator(BPlusTree<TKey, TValue> tree)
    {
      Tree = tree;
    }

    /// <summary>
    /// Copies the leaf and moves before its first record.
    /// The caller holds the top-level read lock.
    /// </summary>
    internal void Load(LeafNode leaf)
    {
      Length = leaf.CopyRecords(ref keys, ref values);
      Node = leaf;
      CurrentIndex = -1;
    }

    /// <summary>
    /// Copies the previous leaf and moves before its first record. Without a
    /// previous leaf, it returns false and keeps the copy of the current leaf.
    /// </summary>
    public bool MoveToPreviousNode()
    {
      var topLevelLocker = Tree.TopLevelLocker;
      try
      {
        topLevelLocker.ReadLock();
        var previous = Node.Previous;
        if (previous == null)
          return false;
        Load(previous);
        return true;
      }
      finally
      {
        topLevelLocker.ReadUnlock();
      }
    }

    /// <summary>
    /// Copies the next leaf and moves before its first record. Without a
    /// next leaf, it returns false and keeps the copy of the current leaf.
    /// </summary>
    public bool MoveToNextNode()
    {
      var topLevelLocker = Tree.TopLevelLocker;
      try
      {
        topLevelLocker.ReadLock();
        var next = Node.Next;
        if (next == null)
          return false;
        Load(next);
        return true;
      }
      finally
      {
        topLevelLocker.ReadUnlock();
      }
    }

    public bool HasNext()
    {
      return CurrentIndex + 1 < Length;
    }

    public bool Next()
    {
      if (!HasNext())
        return false;
      ++CurrentIndex;
      return CurrentIndex < Length;
    }

    public bool HasPrevious()
    {
      return CurrentIndex > 0;
    }

    public bool Previous()
    {
      if (!HasPrevious())
        return false;
      --CurrentIndex;
      return CurrentIndex >= 0;
    }

    /// <summary>
    /// Moves by the offset within the copy of the leaf.
    /// The caller keeps the position on a record of the leaf.
    /// </summary>
    public void Skip(int offset)
    {
      CurrentIndex += offset;
    }

    public void SeekBegin()
    {
      CurrentIndex = 0;
    }

    public void SeekEnd()
    {
      CurrentIndex = Length - 1;
    }

    /// <summary>
    /// Positions at the last key smaller or equal than the key,
    /// or before the first key when there is none.
    /// </summary>
    public void SeekLastKeySmallerOrEqual(
        IRefComparer<TKey> comparer, in TKey key)
    {
      while (true)
      {
        var pos = GetLastSmallerOrEqualPosition(comparer, in key);
        if (pos == -1 && MoveToPreviousNode())
          continue;
        CurrentIndex = pos;
        return;
      }
    }

    /// <summary>
    /// Positions at the first key greater or equal than the key,
    /// or after the last key when there is none.
    /// </summary>
    public void SeekFirstKeyGreaterOrEqual(
        IRefComparer<TKey> comparer, in TKey key)
    {
      while (true)
      {
        var pos = GetFirstGreaterOrEqualPosition(comparer, in key);
        if (pos == Length && MoveToNextNode())
          continue;
        CurrentIndex = pos;
        return;
      }
    }

    /// <summary>
    /// Finds the position of element that is smaller or equal than key.
    /// </summary>
    /// <param name="comparer">The key comparer</param>
    /// <param name="key">The key</param>
    /// <returns>-1 or a valid position</returns>
    public int GetLastSmallerOrEqualPosition(
        IRefComparer<TKey> comparer, in TKey key)
        => BinarySearchAlgorithms
            .LastSmallerOrEqualPosition(keys, 0, Length - 1, comparer, in key);

    /// <summary>
    /// Finds the position of element that is greater or equal than key.
    /// </summary>
    /// <param name="comparer">The key comparer</param>
    /// <param name="key">The key</param>
    /// <returns>The length of the segment or a valid position</returns>
    public int GetFirstGreaterOrEqualPosition(
        IRefComparer<TKey> comparer, in TKey key)
        => BinarySearchAlgorithms
            .FirstGreaterOrEqualPosition(keys, 0, Length - 1, comparer, in key);
  }
}
