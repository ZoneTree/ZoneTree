namespace ZoneTree.Collections;

public sealed class BPlusTreeSeekableIterator<TKey, TValue>
    : ISeekableIterator<TKey, TValue>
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

  BPlusTree<TKey, TValue>.NodeIterator CurrentNode;

  // Every move and seek copies its leaf into this iterator's arrays, so they do not
  // allocate once the arrays fit a full leaf. A seek that finds the tree empty clears
  // CurrentNode but keeps this. Null until the iterator first copies a leaf.
  BPlusTree<TKey, TValue>.NodeIterator NodeIterator;

  // The first leaf is opened on first use. Iterators are usually positioned
  // by a seek, so opening it up front would be wasted work.
  bool IsPositioned;

  public BPlusTreeSeekableIterator(BPlusTree<TKey, TValue> bTree)
  {
    BPlusTree = bTree;
  }

  // Every range seek also probes the mutable segment, often empty after a merge.
  // Remember an empty position until the next seek, which must see later inserts.
  bool PositionOnEmptyTree()
  {
    IsPositioned = true;
    if (BPlusTree.Length != 0)
      return false;
    CurrentNode = null;
    return true;
  }

  bool EnsurePositioned()
  {
    if (!IsPositioned && !PositionOnEmptyTree())
      CurrentNode = NodeIterator = BPlusTree.GetFirstIterator(NodeIterator);
    return CurrentNode != null;
  }

  public bool Next()
  {
    if (!EnsurePositioned())
      return false;
    if (CurrentNode.Next())
      return true;

    if (!CurrentNode.MoveToNextNode())
      return false;
    CurrentNode.SeekBegin();
    return CurrentNode.HasCurrent;
  }

  public bool Prev()
  {
    if (!EnsurePositioned())
      return false;
    if (CurrentNode.Previous())
      return true;

    if (!CurrentNode.MoveToPreviousNode())
      return false;
    CurrentNode.SeekEnd();
    return CurrentNode.HasCurrent;
  }

  public bool SeekBegin()
  {
    if (PositionOnEmptyTree())
      return false;
    CurrentNode = NodeIterator = BPlusTree.GetFirstIterator(NodeIterator);
    CurrentNode.SeekBegin();
    return HasCurrent;
  }

  public bool SeekEnd()
  {
    if (PositionOnEmptyTree())
      return false;
    CurrentNode = NodeIterator = BPlusTree.GetLastIterator(NodeIterator);
    CurrentNode.SeekEnd();
    return HasCurrent;
  }

  public bool SeekToFirstGreaterOrEqualElement(in TKey key)
  {
    if (PositionOnEmptyTree())
      return false;
    CurrentNode = NodeIterator = BPlusTree.GetIteratorWithFirstKeyGreaterOrEqual(in key, NodeIterator);
    return HasCurrent;
  }

  public bool SeekToLastSmallerOrEqualElement(in TKey key)
  {
    if (PositionOnEmptyTree())
      return false;
    CurrentNode = NodeIterator = BPlusTree.GetIteratorWithLastKeySmallerOrEqual(in key, NodeIterator);
    return HasCurrent;
  }

  public void Skip(long offset)
  {
    throw new NotSupportedException();
  }

  public int GetPartIndex() => -1;
}
