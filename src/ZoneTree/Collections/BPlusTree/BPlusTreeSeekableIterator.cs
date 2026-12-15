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
      CurrentNode = BPlusTree.GetFirstIterator();
    return CurrentNode != null;
  }

  public bool Next()
  {
    if (!EnsurePositioned())
      return false;
    if (CurrentNode.Next())
      return true;

    var nextNode = CurrentNode.GetNextNodeIterator();
    if (nextNode == null)
      return false;
    nextNode.SeekBegin();
    CurrentNode = nextNode;
    return nextNode.HasCurrent;
  }

  public bool Prev()
  {
    if (!EnsurePositioned())
      return false;
    if (CurrentNode.Previous())
      return true;

    var prevNode = CurrentNode.GetPreviousNodeIterator();
    if (prevNode == null)
      return false;
    prevNode.SeekEnd();
    CurrentNode = prevNode;
    return prevNode.HasCurrent;
  }

  public bool SeekBegin()
  {
    if (PositionOnEmptyTree())
      return false;
    CurrentNode = BPlusTree.GetFirstIterator();
    CurrentNode.SeekBegin();
    return HasCurrent;
  }

  public bool SeekEnd()
  {
    if (PositionOnEmptyTree())
      return false;
    CurrentNode = BPlusTree.GetLastIterator();
    CurrentNode.SeekEnd();
    return HasCurrent;
  }

  public bool SeekToFirstGreaterOrEqualElement(in TKey key)
  {
    if (PositionOnEmptyTree())
      return false;
    CurrentNode = BPlusTree.GetIteratorWithFirstKeyGreaterOrEqual(in key);
    return HasCurrent;
  }

  public bool SeekToLastSmallerOrEqualElement(in TKey key)
  {
    if (PositionOnEmptyTree())
      return false;
    CurrentNode = BPlusTree.GetIteratorWithLastKeySmallerOrEqual(in key);
    return HasCurrent;
  }

  public void Skip(long offset)
  {
    throw new NotSupportedException();
  }

  public int GetPartIndex() => -1;
}
