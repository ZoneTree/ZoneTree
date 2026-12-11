using System.Buffers;
using ZoneTree.Collections;
using ZoneTree.Core;
using ZoneTree.Options;

namespace ZoneTree.Segments.InMemory;

/// <summary>
/// The in-memory segment of one large transaction's writes, which skip the write ahead log.
/// </summary>
/// <remarks>
/// The tree reads it before every other segment, so the transaction reads its own writes, and the
/// versions it holds stay invisible to the others until the commit, like the versions in the mutable
/// segment. Merges, backups and record counts ignore it. At the commit, its records merge into the disk
/// segment: see <see cref="ZoneTree{TKey, TValue}.MergeIntoDiskSegment"/>. Nothing in it survives a
/// crash, which is right: the transaction did not commit.
/// </remarks>
internal sealed class IngestSegment<TKey, TValue>
{
  readonly BPlusTree<TKey, TValue> Tree;

  public IngestSegment(ZoneTreeOptions<TKey, TValue> options)
  {
    Tree = new BPlusTree<TKey, TValue>(
        options.Comparer,
        options.BPlusTreeLockMode,
        new IncrementalIdProvider(),
        options.BPlusTreeNodeSize,
        options.BPlusTreeLeafSize);
  }

  public long Length => Tree.Length;

  public void Upsert(in TKey key, in TValue value) => Tree.Upsert(in key, in value, out _);

  public void UpsertMany(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values)
  {
    var opIndexes = ArrayPool<long>.Shared.Rent(keys.Length);
    try
    {
      var written = 0;
      Tree.UpsertMany(keys, values, opIndexes, ref written);
    }
    finally
    {
      ArrayPool<long>.Shared.Return(opIndexes);
    }
  }

  public SegmentVisitAction Visit<TVisitor>(in TKey key, ref TVisitor visitor)
      where TVisitor : struct, ISegmentRecordVisitor<TKey, TValue>
      => Tree.Visit(in key, ref visitor);

  public ISeekableIterator<TKey, TValue> GetSeekableIterator()
      => new BPlusTreeSeekableIterator<TKey, TValue>(Tree);
}
