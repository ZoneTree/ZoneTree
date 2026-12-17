using ZoneTree.Collections;
using ZoneTree.WAL;
using ZoneTree.Logging;
using ZoneTree.Serializers;
using ZoneTree.Comparers;
using ZoneTree.Segments.RandomAccess;
using ZoneTree.PresetTypes;
using ZoneTree.Hashers;

namespace ZoneTree.Options;

/// <summary>
/// A delegate to query key-value pair deletion state.
/// </summary>
/// <typeparam name="TValue">The value type</typeparam>
/// <typeparam name="TKey">The key type</typeparam>
/// <param name="value">Key to be queried</param>
/// <param name="value">Value to be queried</param>
/// <returns>true if the key-value pair is deleted, false otherwise</returns>
public delegate bool IsDeletedDelegate<TKey, TValue>(in TKey key, in TValue value);

/// <summary>
/// Determines whether every record in an inclusive, comparer-ordered range is deleted.
/// Returning true must guarantee deletion of all records, not just the endpoints.
/// </summary>
/// <typeparam name="TKey">The key type.</typeparam>
/// <typeparam name="TValue">The value type.</typeparam>
/// <param name="firstKey">The first key in the range.</param>
/// <param name="firstValue">The value of the first record.</param>
/// <param name="lastKey">The last key in the range.</param>
/// <param name="lastValue">The value of the last record.</param>
/// <returns>True if every record in the range is deleted; otherwise false.</returns>
public delegate bool IsRangeDeletedDelegate<TKey, TValue>(
    in TKey firstKey, in TValue firstValue, in TKey lastKey, in TValue lastValue);

/// <summary>
/// A delegate to mark a value deleted.
/// </summary>
/// <typeparam name="TValue">The value type</typeparam>
/// <param name="value">The value to be marked as deleted</param>
public delegate void MarkValueDeletedDelegate<TValue>(ref TValue value);

/// <summary>
/// Creates the filter of one merge operation.
/// </summary>
/// <typeparam name="TKey">The key type.</typeparam>
/// <typeparam name="TValue">The value type.</typeparam>
/// <param name="context">Describes the merge.</param>
/// <returns>The filter, or null to merge without filtering.</returns>
public delegate IMergeFilter<TKey, TValue> MergeFilterFactory<TKey, TValue>(MergeFilterContext context);

/// <summary>
/// Describes the merge a filter is created for.
/// </summary>
public readonly record struct MergeFilterContext
{
  /// <summary>
  /// True when no record older than the merged records remains outside the
  /// merge, so dropping a record cannot expose an older one.
  /// </summary>
  public bool IncludesOldestRecords { get; init; }

  /// <summary>
  /// The id of the newest in-memory segment the merge writes to the disk, or 0 when
  /// the merge only reads disk segments. The records of that segment and of every
  /// older one are durable once the merge completes, together with its output.
  /// </summary>
  public long NewestMergedSegmentId { get; init; }
}

/// <summary>
/// Represents configuration options of a ZoneTree.
/// </summary>
/// <typeparam name="TKey">The key type</typeparam>
/// <typeparam name="TValue">The value type</typeparam>
public sealed class ZoneTreeOptions<TKey, TValue>
{
  /// <summary>
  /// Mutable segment maximum key-value pair count.
  /// When the maximum count is reached
  /// MoveMutableSegmentForward is called and current mutable segment is enqueued to
  /// the ReadOnlySegments layer.
  /// Larger values keep more records in the mutable segment before it moves forward.
  /// </summary>
  public int MutableSegmentMaxItemCount { get; set; } = DefaultValues.MutableSegmentMaxItemCount;

  /// <summary>
  /// Requested Bloom-filter bits per mutable-segment item. Higher values reduce
  /// false positives but use more memory. The allocation is rounded up to a
  /// power of two. Setting this value to zero disables the mutable-segment
  /// Bloom filter. A key hasher is required when this value is greater than
  /// zero. Valid values are between 0 and 64. Default value is 8.
  /// </summary>
  public int MutableSegmentBloomFilterBitsPerItem { get; set; } =
      DefaultValues.MutableSegmentBloomFilterBitsPerItem;

  /// <summary>
  /// Disk segment maximum key-value pair count.
  /// After a merge creates a disk segment, segments larger than this value are
  /// enqueued into the bottom segments layer.
  /// </summary>
  public int DiskSegmentMaxItemCount { get; set; } = DefaultValues.DiskSegmentMaxItemCount;

  /// <summary>
  /// The key comparer.
  /// </summary>
  public IRefComparer<TKey> Comparer { get; set; }

  /// <summary>
  /// The optional key prefix provider, whose prefixes must agree with
  /// <see cref="Comparer"/>. When it is set, disk segments keep the prefixes of their
  /// keys in memory and search them before comparing full keys, which makes point
  /// reads and seeks faster for keys that are costly to read and compare.
  /// </summary>
  public IKeyPrefixProvider<TKey> KeyPrefixProvider { get; set; }

  /// <summary>
  /// The key hasher. Keys considered equal by <see cref="Comparer"/> must
  /// produce the same hash code. Required when
  /// <see cref="MutableSegmentBloomFilterBitsPerItem"/> is greater than zero, and for
  /// <see cref="IZoneTree{TKey, TValue}.Lock(in TKey)"/> when <see cref="LockStripeCount"/>
  /// is greater than one.
  /// </summary>
  public IKeyHasher<TKey> KeyHasher { get; set; }

  /// <summary>
  /// The key serializer.
  /// </summary>
  public ISerializer<TKey> KeySerializer { get; set; }

  /// <summary>
  /// The value serializer.
  /// </summary>
  public ISerializer<TValue> ValueSerializer { get; set; }

  /// <summary>
  /// Delegate to query key-value pair deletion state.
  /// </summary>
  public IsDeletedDelegate<TKey, TValue> IsDeleted { get; set; }

  /// <summary>
  /// Optional merge optimization that allows entire multipart disk-segment parts
  /// to be removed using their first and last key/value pairs. Null disables it.
  /// True must guarantee that every record in the inclusive range is deleted
  /// according to IsDeleted, and that deletion will remain valid after removal.
  /// Only the oldest merge input is eligible, when no older bottom segments remain,
  /// so dropping a part cannot expose older values. Reads still use IsDeleted.
  /// The delegate must be safe to call from concurrent merge threads.
  /// </summary>
  public IsRangeDeletedDelegate<TKey, TValue> IsRangeDeleted { get; set; }

  /// <summary>
  /// Delegate to mark value deleted.
  /// </summary>
  public MarkValueDeletedDelegate<TValue> MarkValueDeleted { get; set; }

  /// <summary>
  /// Write Ahead Log Options. The options are used
  /// to create new Write Ahead Logs.
  /// Existing WALs are created with their existing options.
  /// </summary>
  public WriteAheadLogOptions WriteAheadLogOptions { get; set; } = new();

  /// <summary>
  /// Disk Segment options. The options are used
  /// to create new disk segments.
  /// Existing disk segments are created with
  /// their existing options.
  /// </summary>
  public DiskSegmentOptions DiskSegmentOptions { get; set; } = new();

  /// <summary>
  /// Controls lock granularity of in-memory BPlusTree that represents the
  /// mutable segment.
  /// </summary>
  public BPlusTreeLockMode BPlusTreeLockMode { get; set; } = DefaultValues.BPlusTreeLockMode;

  /// <summary>
  /// The B+Tree node size.
  /// Larger values can reduce tree height, but each node holds more keys in memory.
  /// </summary>
  public int BPlusTreeNodeSize { get; set; } = DefaultValues.BPlusTreeNodeSize;

  /// <summary>
  /// The B+Tree leaf size.
  /// Larger values can improve scan locality, but each leaf holds more records in memory.
  /// </summary>
  public int BPlusTreeLeafSize { get; set; } = DefaultValues.BPlusTreeLeafSize;

  /// <summary>
  /// The number of locks that <see cref="IZoneTree{TKey, TValue}.Lock(in TKey)"/> chooses from.
  /// A key takes the lock of its stripe, which the <see cref="KeyHasher"/> chooses, so different
  /// keys can share a lock and wait for each other. More stripes make that rarer and cost
  /// memory once the tree locks a key. The value is rounded up to a power of two,
  /// and 1 makes every key use the same lock. Default value is 1024.
  /// </summary>
  public int LockStripeCount { get; set; } = DefaultValues.LockStripeCount;

  /// <summary>
  /// Allows unsafe numeric option values for advanced or test configurations.
  /// Required components, enum values, and compression method/level compatibility
  /// are still validated.
  /// </summary>
  public bool AllowUnsafeOptionValues { get; set; }

  /// <summary>
  /// Skips the stored type name checks for keys, values, comparers and serializers
  /// when opening a tree. Defaults to false. The database version is still checked.
  /// </summary>
  /// <remarks>
  /// Use only when the new types preserve the stored byte formats, key equality
  /// and ordering. The open records the current type names, so later opens check
  /// against them without this option.
  /// </remarks>
  public bool SkipMetadataTypeValidation { get; set; }

  /// <summary>
  /// The logger of the tree, which reports the errors and warnings of its background work.
  /// The default <see cref="ConsoleLogger"/> writes warnings and errors to the standard error stream.
  /// </summary>
  public IZoneTreeLogger Logger { get; set; } = new ConsoleLogger();

  /// <summary>
  /// Tries validate ZoneTree options without throwing an exception.
  /// </summary>
  /// <param name="exception">The exception outcome of validation.</param>
  /// <returns>true if validation succeeds, false otherwise.</returns>
  public bool TryValidate(out Exception exception)
  {
    return ZoneTreeOptionsValidator.TryValidate(this, out exception);
  }

  /// <summary>
  /// Validates the ZoneTree options.
  /// </summary>
  public void Validate()
  {
    if (!TryValidate(out Exception exception))
      throw exception;
  }

  /// <summary>
  /// Configures the write ahead log provider.
  /// </summary>
  public IWriteAheadLogProvider WriteAheadLogProvider { get; set; }

  /// <summary>
  /// Configures the random access device manager.
  /// </summary>
  public IRandomAccessDeviceManager RandomAccessDeviceManager { get; set; }

  /// <summary>
  /// If the ZoneTree contains only a single segment (which is the mutable segment),
  /// there is an opportunity to perform a hard delete of the soft deleted values.
  /// If enabled, the tree performs garbage collection on load if it is applicable.
  /// </summary>
  public bool EnableSingleSegmentGarbageCollection { get; set; }

  /// <summary>
  /// Optional factory of filters that can drop records while merging segments.
  /// A new filter is created for every merge, and it sees the merged records in
  /// key order, after deleted records and older duplicates are removed.
  /// Null disables filtering.
  /// </summary>
  public MergeFilterFactory<TKey, TValue> MergeFilterFactory { get; set; }

  /// <summary>
  /// Creates default delete delegates for nullable types if they are not already set.
  /// </summary>
  public void CreateDefaultDeleteDelegates()
  {
    if (IsDeleted == null)
      IsDeleted = ComponentsForKnownTypes.GetIsDeleted<TKey, TValue>();
    if (MarkValueDeleted == null)
      MarkValueDeleted = ComponentsForKnownTypes.GetMarkValueDeleted<TValue>();
  }

  /// <summary>
  /// Disables deletion to be able to insert default values of the value type.
  /// Databases created with this option are not able to delete records.
  /// </summary>
  public void DisableDeletion()
  {
    IsDeleted = (in TKey _, in TValue _) => false;
    MarkValueDeleted = (ref TValue _) => { };
  }
}
