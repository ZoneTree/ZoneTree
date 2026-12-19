namespace ZoneTree.Collections;

public sealed class FrozenBPlusTreeSeekableIterator<TKey, TValue>
    : ISeekableIterator<TKey, TValue>, IBufferedSeekableIterator<TKey, TValue>
{
  public TKey CurrentKey =>
      HasCurrent ?
      CurrentNode.CurrentKey :
      throw new IndexOutOfRangeException(
          "Iterator is not in a valid position. Have you forgotten to call Next() or Prev()?");

  public TValue CurrentValue =>
      HasCurrent ?
      CurrentNode.CurrentValue :
      throw new IndexOutOfRangeException(
          "Iterator is not in a valid position. Did you forget to call Next() or Prev()?");

  public bool HasCurrent => CurrentNode != null && CurrentNode.HasCurrent;

  public bool IsBeginningOfAPart => false;

  public bool IsEndOfAPart => false;

  public bool IsFullyFrozen => BPlusTree.IsReadOnly;

  readonly BPlusTree<TKey, TValue> BPlusTree;

  // Created on first use, and then moved from leaf to leaf and seek to
  // seek, so the moves and the seeks of the iterator allocate nothing.
  BPlusTree<TKey, TValue>.FrozenNodeIterator CurrentNode;

  // The first leaf is opened on first use. Iterators are usually positioned
  // by a seek, so opening it up front would be wasted work.
  bool IsPositioned;

  public FrozenBPlusTreeSeekableIterator(BPlusTree<TKey, TValue> bTree)
  {
    BPlusTree = bTree;
  }

  void EnsurePositioned()
  {
    if (IsPositioned)
      return;
    CurrentNode = BPlusTree.GetFrozenFirstIterator(CurrentNode);
    IsPositioned = true;
  }

  public bool Next()
  {
    EnsurePositioned();
    if (CurrentNode.Next())
      return true;

    if (!CurrentNode.MoveToNextNode())
      return false;
    CurrentNode.SeekBegin();
    return CurrentNode.HasCurrent;
  }

  public bool Prev()
  {
    EnsurePositioned();
    if (CurrentNode.Previous())
      return true;

    if (!CurrentNode.MoveToPreviousNode())
      return false;
    CurrentNode.SeekEnd();
    return CurrentNode.HasCurrent;
  }

  /// <summary>
  /// Returns the arrays of the current leaf, which hold its records in place: the index of
  /// the current record in them, and the number of records from the current one on in the
  /// direction of the iteration. Forward, they are the records at the index and after it;
  /// in reverse, the records at the index and before it.
  /// </summary>
  /// <remarks>
  /// The tree is read-only, so its leaves never change: the records need no copy. A caller
  /// that reads records from the arrays moves past them with <see cref="SkipInBuffer(int)"/>.
  /// </remarks>
  public int PeekBuffer(bool isReverse, out TKey[] keys, out TValue[] values, out int index)
  {
    if (!HasCurrent)
      throw new IndexOutOfRangeException(
          "Iterator is not in a valid position. Have you forgotten to call Next() or Prev()?");
    var node = CurrentNode;
    var leaf = node.Node;
    keys = leaf.Keys;
    values = leaf.Values;
    index = node.Position;
    return isReverse ? index + 1 : leaf.Length - index;
  }

  /// <summary>
  /// Moves by the offset within the current leaf, onto one
  /// of the records that <see cref="PeekBuffer"/> returned.
  /// </summary>
  public void SkipInBuffer(int offset)
  {
    CurrentNode.Skip(offset);
  }

  public bool SeekBegin()
  {
    IsPositioned = true;
    CurrentNode = BPlusTree.GetFrozenFirstIterator(CurrentNode);
    CurrentNode.SeekBegin();
    return HasCurrent;
  }

  public bool SeekEnd()
  {
    IsPositioned = true;
    CurrentNode = BPlusTree.GetFrozenLastIterator(CurrentNode);
    CurrentNode.SeekEnd();
    return HasCurrent;
  }

  public bool SeekToFirstGreaterOrEqualElement(in TKey key)
  {
    IsPositioned = true;
    CurrentNode = BPlusTree.GetFrozenIteratorWithFirstKeyGreaterOrEqual(in key, CurrentNode);
    return HasCurrent;
  }

  public bool SeekToLastSmallerOrEqualElement(in TKey key)
  {
    IsPositioned = true;
    CurrentNode = BPlusTree.GetFrozenIteratorWithLastKeySmallerOrEqual(in key, CurrentNode);
    return HasCurrent;
  }

  public void Skip(long offset)
  {
    throw new NotSupportedException();
  }

  public int GetPartIndex() => -1;
}
