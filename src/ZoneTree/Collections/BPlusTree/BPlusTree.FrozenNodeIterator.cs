using ZoneTree.Comparers;

namespace ZoneTree.Collections;

public sealed partial class BPlusTree<TKey, TValue>
{
  /// <summary>
  /// Iterates the records of a leaf of a read-only tree in place, and moves to other leaves
  /// without allocating, so one iterator serves every leaf and seek of a scan.
  /// </summary>
  public sealed class FrozenNodeIterator
  {
    public LeafNode Node { get; private set; }

    public TKey CurrentKey => Node.Keys[CurrentIndex];

    public TValue CurrentValue => Node.Values[CurrentIndex];

    public bool HasCurrent => CurrentIndex >= 0 && CurrentIndex < Node.Length;

    /// <summary>
    /// The index of the current record in the leaf's keys and values.
    /// </summary>
    public int Position => CurrentIndex;

    int CurrentIndex = -1;

    public FrozenNodeIterator(LeafNode leafNode)
    {
      Node = leafNode;
    }

    /// <summary>
    /// Moves to the leaf, before its first record.
    /// </summary>
    internal void Load(LeafNode leaf)
    {
      Node = leaf;
      CurrentIndex = -1;
    }

    /// <summary>
    /// Moves to the previous leaf, before its first record. Without a
    /// previous leaf, it returns false and keeps its position.
    /// </summary>
    public bool MoveToPreviousNode()
    {
      var previous = Node.Previous;
      if (previous == null)
        return false;
      Load(previous);
      return true;
    }

    /// <summary>
    /// Moves to the next leaf, before its first record. Without a
    /// next leaf, it returns false and keeps its position.
    /// </summary>
    public bool MoveToNextNode()
    {
      var next = Node.Next;
      if (next == null)
        return false;
      Load(next);
      return true;
    }

    public bool HasNext()
    {
      return CurrentIndex + 1 < Node.Length;
    }

    public bool Next()
    {
      if (!HasNext())
        return false;
      ++CurrentIndex;
      return CurrentIndex < Node.Length;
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
    /// Moves by the offset within the leaf.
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
      CurrentIndex = Node.Length - 1;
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
        if (pos == Node.Length && MoveToNextNode())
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
            .LastSmallerOrEqualPosition(Node.Keys, 0, Node.Length - 1, comparer, in key);

    /// <summary>
    /// Finds the position of element that is greater or equal than key.
    /// </summary>
    /// <param name="comparer">The key comparer</param>
    /// <param name="key">The key</param>
    /// <returns>The length of the segment or a valid position</returns>
    public int GetFirstGreaterOrEqualPosition(
        IRefComparer<TKey> comparer, in TKey key)
        => BinarySearchAlgorithms
            .FirstGreaterOrEqualPosition(Node.Keys, 0, Node.Length - 1, comparer, in key);
  }
}
