using ZoneTree.Collections.BPlusTreeLocks;
using ZoneTree.Comparers;
using ZoneTree.Core;

namespace ZoneTree.Collections;

/// <summary>
/// In memory B+Tree.
/// This class is thread-safe.
/// </summary>
/// <typeparam name="TKey">Key Type</typeparam>
/// <typeparam name="TValue">Value Type</typeparam>
public sealed partial class BPlusTree<TKey, TValue>
{
  ILocker TopLevelLocker;

  readonly int NodeSize = 128;

  readonly int LeafSize = 128;

  volatile Node Root;

  volatile LeafNode FirstLeafNode;

  volatile LeafNode LastLeafNode;

  // The last leaf once its parent links it. A write to a leaf that the search cannot
  // reach yet would be invisible after it completes, so writes use this field.
  volatile LeafNode LastLinkedLeafNode;

  public readonly IRefComparer<TKey> Comparer;

  volatile int _length;

  public int Length => _length;

  public readonly BPlusTreeLockMode LockMode;

  readonly bool HasNodeLocks;

  public IIncrementalIdProvider OpIndexProvider { get; }

  volatile bool _isReadOnly;

  public bool IsReadOnly { get => _isReadOnly; set => _isReadOnly = value; }

  public BPlusTree(
      IRefComparer<TKey> comparer,
      BPlusTreeLockMode lockMode,
      IIncrementalIdProvider indexOpProvider = null,
      int nodeSize = 128,
      int leafSize = 128)
  {
    // A split takes its pivot after the middle key of a full node,
    // so a node needs at least 2 keys.
    if (nodeSize < 2)
      throw new ArgumentOutOfRangeException(nameof(nodeSize), nodeSize, "A node holds at least 2 keys.");
    if (leafSize < 2)
      throw new ArgumentOutOfRangeException(nameof(leafSize), leafSize, "A leaf holds at least 2 keys.");
    NodeSize = nodeSize;
    LeafSize = leafSize;
    Comparer = comparer;
    OpIndexProvider = indexOpProvider ?? new IncrementalIdProvider();
    TopLevelLocker = lockMode switch
    {
      BPlusTreeLockMode.TopLevelMonitor => new MonitorLock(),
      BPlusTreeLockMode.TopLevelReaderWriter => new ReadWriteLock(),
      BPlusTreeLockMode.NoLock or BPlusTreeLockMode.NodeLevelMonitor or BPlusTreeLockMode.NodeLevelReaderWriter => NoLock.Instance,
      _ => throw new NotSupportedException(),
    };
    LockMode = lockMode;
    HasNodeLocks = lockMode is BPlusTreeLockMode.NodeLevelMonitor or BPlusTreeLockMode.NodeLevelReaderWriter;
    Root = new LeafNode(GetNodeLocker(), leafSize);
    FirstLeafNode = Root as LeafNode;
    LastLeafNode = FirstLeafNode;
    LastLinkedLeafNode = FirstLeafNode;
  }

  ILocker GetNodeLocker() => LockMode switch
  {
    BPlusTreeLockMode.TopLevelMonitor or
    BPlusTreeLockMode.TopLevelReaderWriter or
    BPlusTreeLockMode.NoLock => NoLock.Instance,

    BPlusTreeLockMode.NodeLevelMonitor => new MonitorLock(),
    BPlusTreeLockMode.NodeLevelReaderWriter => new ReadWriteLock(),
    _ => throw new NotSupportedException(),
  };

  public void WriteLock()
  {
    TopLevelLocker.WriteLock();
  }

  public void WriteUnlock()
  {
    TopLevelLocker.WriteUnlock();
  }

  /// <summary>
  /// Returns an iterator at the last key smaller than or equal to the key, or before the first key when there is
  /// none. It copies the leaf into the given iterator, which keeps its arrays, or into a new one when none is given.
  /// </summary>
  public NodeIterator GetIteratorWithLastKeySmallerOrEqual(in TKey key, NodeIterator iterator = null)
  {
    var topLevelLocker = TopLevelLocker;
    try
    {
      topLevelLocker.ReadLock();
      iterator ??= new NodeIterator(this);
      iterator.Load(GetLeafNode(key));
      iterator.SeekLastKeySmallerOrEqual(Comparer, in key);
      return iterator;
    }
    finally
    {
      topLevelLocker.ReadUnlock();
    }
  }

  /// <summary>
  /// Returns an iterator at the first key greater than or equal to the key, or after the last key when there is
  /// none. It copies the leaf into the given iterator, which keeps its arrays, or into a new one when none is given.
  /// </summary>
  public NodeIterator GetIteratorWithFirstKeyGreaterOrEqual(in TKey key, NodeIterator iterator = null)
  {
    var topLevelLocker = TopLevelLocker;
    try
    {
      topLevelLocker.ReadLock();
      iterator ??= new NodeIterator(this);
      iterator.Load(GetLeafNode(key));
      iterator.SeekFirstKeyGreaterOrEqual(Comparer, in key);
      return iterator;
    }
    finally
    {
      topLevelLocker.ReadUnlock();
    }
  }

  /// <summary>
  /// Returns an iterator of the read-only tree at the last key smaller than or equal to the
  /// key, or before the first key when there is none: the given iterator, or a new one when
  /// none is given.
  /// </summary>
  public FrozenNodeIterator GetFrozenIteratorWithLastKeySmallerOrEqual(in TKey key, FrozenNodeIterator iterator = null)
  {
    iterator = MoveFrozenIterator(iterator, GetFrozenLeafNode(key));
    iterator.SeekLastKeySmallerOrEqual(Comparer, in key);
    return iterator;
  }

  /// <summary>
  /// Returns an iterator of the read-only tree at the first key greater than or equal to the
  /// key, or after the last key when there is none: the given iterator, or a new one when
  /// none is given.
  /// </summary>
  public FrozenNodeIterator GetFrozenIteratorWithFirstKeyGreaterOrEqual(in TKey key, FrozenNodeIterator iterator = null)
  {
    iterator = MoveFrozenIterator(iterator, GetFrozenLeafNode(key));
    iterator.SeekFirstKeyGreaterOrEqual(Comparer, in key);
    return iterator;
  }

  /// <summary>
  /// Moves the iterator to the leaf, or creates one there when none is given.
  /// </summary>
  static FrozenNodeIterator MoveFrozenIterator(FrozenNodeIterator iterator, LeafNode leaf)
  {
    if (iterator == null)
      return leaf.CreateFrozenIterator();
    iterator.Load(leaf);
    return iterator;
  }

  /// <summary>
  /// Returns an iterator before the first key. It copies the first leaf into the
  /// given iterator, which keeps its arrays, or into a new one when none is given.
  /// </summary>
  public NodeIterator GetFirstIterator(NodeIterator iterator = null)
  {
    var topLevelLocker = TopLevelLocker;
    try
    {
      topLevelLocker.ReadLock();
      iterator ??= new NodeIterator(this);
      iterator.Load(FirstLeafNode);
      return iterator;
    }
    finally
    {
      topLevelLocker.ReadUnlock();
    }
  }

  /// <summary>
  /// Returns an iterator of the read-only tree before its first key: the given iterator,
  /// or a new one when none is given.
  /// </summary>
  public FrozenNodeIterator GetFrozenFirstIterator(FrozenNodeIterator iterator = null)
  {
    return MoveFrozenIterator(iterator, FirstLeafNode);
  }

  /// <summary>
  /// Returns an iterator before the first key of the last leaf. It copies the last
  /// leaf into the given iterator, which keeps its arrays, or into a new one when none is given.
  /// </summary>
  public NodeIterator GetLastIterator(NodeIterator iterator = null)
  {
    var topLevelLocker = TopLevelLocker;
    try
    {
      topLevelLocker.ReadLock();
      iterator ??= new NodeIterator(this);
      iterator.Load(LastLeafNode);
      return iterator;
    }
    finally
    {
      topLevelLocker.ReadUnlock();
    }
  }

  /// <summary>
  /// Returns an iterator of the read-only tree before the first key of its last leaf:
  /// the given iterator, or a new one when none is given.
  /// </summary>
  public FrozenNodeIterator GetFrozenLastIterator(FrozenNodeIterator iterator = null)
  {
    return MoveFrozenIterator(iterator, LastLeafNode);
  }

  public void SetNextOpIndex(long nextId)
      => OpIndexProvider.SetNextId(nextId);

  public long LastOpIndex => OpIndexProvider.LastId;
}
