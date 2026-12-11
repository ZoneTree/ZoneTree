using ZoneTree.AbstractFileStream;
using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Core;
using ZoneTree.Logging;
using ZoneTree.Hashers;
using ZoneTree.Options;
using ZoneTree.Segments;
using ZoneTree.Segments.Disk;
using ZoneTree.Segments.MultiPart;
using ZoneTree.Segments.RandomAccess;
using ZoneTree.Serializers;
using ZoneTree.WAL;

namespace ZoneTree.UnitTests;

public sealed class MultiPartDiskSegmentLeaseTests
{
  [Test]
  public void DeferredDropPreservesTheFirstExclusionPlan()
  {
    var options = CreateOptions();
    var deviceManager = options.RandomAccessDeviceManager;
    var idProvider = new IncrementalIdProvider();
    IDiskSegment<int, int> preservedPart = null;
    IDiskSegment<int, int> droppedPart = null;
    IDiskSegment<int, int> multiPart = null;
    var iteratorAttached = false;

    try
    {
      preservedPart = CreatePart(options, idProvider, 1, 2);
      droppedPart = CreatePart(options, idProvider, 3, 4);
      using (var creator = new MultiPartDiskSegmentCreator<int, int>(
          options,
          idProvider))
      {
        creator.Append(preservedPart, 1, 2, 1, 2);
        creator.Append(droppedPart, 3, 4, 3, 4);
        multiPart = creator.CreateReadOnlyDiskSegment();
      }

      var excludedPartIds = new HashSet<long> { preservedPart.SegmentId };
      multiPart.AttachIterator();
      iteratorAttached = true;

      multiPart.Drop(excludedPartIds);
      excludedPartIds.Clear();
      multiPart.Drop();

      Assert.Multiple(() =>
      {
        Assert.That(DeviceExists(deviceManager, preservedPart), Is.True);
        Assert.That(DeviceExists(deviceManager, droppedPart), Is.True);
        Assert.That(MultiPartMetadataExists(deviceManager, multiPart), Is.True);
      });

      multiPart.DetachIterator();
      iteratorAttached = false;

      Assert.Multiple(() =>
      {
        Assert.That(DeviceExists(deviceManager, preservedPart), Is.True);
        Assert.That(DeviceExists(deviceManager, droppedPart), Is.False);
        Assert.That(MultiPartMetadataExists(deviceManager, multiPart), Is.False);
        var keyHashProvider = new KeyHashProvider<int>();
        Assert.That(preservedPart.TryGet(1, out var value, ref keyHashProvider), Is.True);
        Assert.That(value, Is.EqualTo(1));
      });
    }
    finally
    {
      if (iteratorAttached)
        multiPart.DetachIterator();
      multiPart?.Drop();
      preservedPart?.Drop();
      droppedPart?.Drop();
      deviceManager.DropStore();
    }
  }

  /// <summary>
  /// A merge that replaces a segment reuses some of its parts, and a later merge that rewrites such a
  /// part drops it with the segment that reused it. The iterators of the replaced segment still read
  /// the part, so it stays until they detach.
  /// </summary>
  [Test]
  public void APartANewerSegmentDropsStaysForTheIteratorsOfTheSegmentItReplaced()
  {
    var options = CreateOptions();
    var deviceManager = options.RandomAccessDeviceManager;
    var idProvider = new IncrementalIdProvider();
    var first = CreatePart(options, idProvider, 1, 2);
    var shared = CreatePart(options, idProvider, 3, 4);
    var rewritten = CreatePart(options, idProvider, 1, 2);
    IDiskSegment<int, int> older;
    IDiskSegment<int, int> newer;
    using (var creator = new MultiPartDiskSegmentCreator<int, int>(options, idProvider))
    {
      creator.Append(first, 1, 2, 1, 2);
      creator.Append(shared, 3, 4, 3, 4);
      older = creator.CreateReadOnlyDiskSegment();
    }
    using (var creator = new MultiPartDiskSegmentCreator<int, int>(options, idProvider))
    {
      creator.Append(rewritten, 1, 2, 1, 2);
      creator.Append(shared, 3, 4, 3, 4);
      newer = creator.CreateReadOnlyDiskSegment();
    }
    var iteratorAttached = false;
    try
    {
      older.AttachIterator();
      iteratorAttached = true;
      // The newer segment replaced the older one, reusing the shared part, and a later merge
      // replaced the newer one, rewriting every part.
      older.Drop(new HashSet<long> { shared.SegmentId });
      newer.Drop();

      Assert.Multiple(() =>
      {
        Assert.That(DeviceExists(deviceManager, shared), Is.True);
        Assert.That(DeviceExists(deviceManager, first), Is.True);
        Assert.That(DeviceExists(deviceManager, rewritten), Is.False);
        var keyHashProvider = new KeyHashProvider<int>();
        Assert.That(older.TryGet(3, out var value, ref keyHashProvider), Is.True);
        Assert.That(value, Is.EqualTo(3));
      });

      older.DetachIterator();
      iteratorAttached = false;

      Assert.Multiple(() =>
      {
        Assert.That(DeviceExists(deviceManager, shared), Is.False);
        Assert.That(DeviceExists(deviceManager, first), Is.False);
        Assert.That(MultiPartMetadataExists(deviceManager, older), Is.False);
        Assert.That(MultiPartMetadataExists(deviceManager, newer), Is.False);
      });
    }
    finally
    {
      if (iteratorAttached)
        older.DetachIterator();
      deviceManager.DropStore();
    }
  }

  /// <summary>
  /// A snapshot iterator reads the disk segment it began with to the end, while a merge replaces it,
  /// reusing its parts, and another merge rewrites one of them.
  /// </summary>
  [Test]
  public void ASnapshotIteratorReadsPartsThatLaterMergesRewrite()
  {
    using var tree = new ZoneTreeFactory<int, int>(new InMemoryFileStreamProvider())
        .SetDataDirectory("data")
        .SetLogger(SilentTestLogger.Instance)
        .Configure(options => options.AllowUnsafeOptionValues = true)
        .SetMutableSegmentMaxItemCount(100_000)
        .ConfigureDiskSegmentOptions(options =>
        {
          options.MinimumRecordCount = 300;
          options.MaximumRecordCount = 700;
        })
        .OpenOrCreate();
    var maintenance = tree.Maintenance;
    void merge(int key)
    {
      tree.Upsert(key, key + 1);
      maintenance.MoveMutableSegmentForward();
      maintenance.StartMergeOperation().Join();
    }
    for (var key = 0; key < 20_000; key += 2)
      tree.Upsert(key, key + 1);
    maintenance.MoveMutableSegmentForward();
    maintenance.StartMergeOperation().Join();
    Assert.That(maintenance.DiskSegment.GetPartCount(), Is.GreaterThan(10));

    using var iterator = tree.CreateIterator(IteratorType.Snapshot);
    Assert.That(iterator.Next(), Is.True);
    Assert.That(iterator.CurrentKey, Is.Zero);
    // The first merge rewrites the first part and reuses the others; the second rewrites a part
    // in the middle, which the first merge reused.
    merge(1);
    merge(10_001);

    var count = 1;
    while (iterator.Next())
    {
      Assert.That(iterator.CurrentKey, Is.EqualTo(2 * count));
      ++count;
    }
    Assert.That(count, Is.EqualTo(10_000));
  }

  static ZoneTreeOptions<int, int> CreateOptions()
  {
    var logger = new ConsoleLogger(ZoneTreeLogLevel.Error);
    var options = new ZoneTreeOptions<int, int>
    {
      Comparer = new Int32ComparerAscending(),
      KeyHasher = new DefaultKeyHasher<int>(),
      KeySerializer = new Int32Serializer(),
      ValueSerializer = new Int32Serializer(),
      Logger = logger,
      WriteAheadLogProvider = new NullWriteAheadLogProvider(),
      RandomAccessDeviceManager = new RandomAccessDeviceManager(
          logger,
          new InMemoryFileStreamProvider(),
          "data/DeferredDropPreservesTheFirstExclusionPlan"),
      DiskSegmentOptions = new DiskSegmentOptions
      {
        Mode = DiskSegmentMode.MultiPartDiskSegment,
        CompressionMethod = CompressionMethod.None,
        CompressionLevel = 0,
        CompressionBlockSize = 1024,
        MinimumRecordCount = 1,
        MaximumRecordCount = 100,
        DefaultSparseArrayStepSize = 0,
      },
      AllowUnsafeOptionValues = true,
    };
    options.DisableDeletion();
    options.Validate();
    return options;
  }

  static IDiskSegment<int, int> CreatePart(
      ZoneTreeOptions<int, int> options,
      IIncrementalIdProvider idProvider,
      params int[] keys)
  {
    using var creator = new DiskSegmentCreator<int, int>(options, idProvider);
    foreach (var key in keys)
      creator.Append(key, key, IteratorPosition.None);
    return creator.CreateReadOnlyDiskSegment();
  }

  static bool DeviceExists(
      IRandomAccessDeviceManager deviceManager,
      IDiskSegment<int, int> segment)
  {
    return deviceManager.DeviceExists(
        segment.SegmentId,
        DiskSegmentConstants.DataCategory,
        isCompressed: true);
  }

  static bool MultiPartMetadataExists(
      IRandomAccessDeviceManager deviceManager,
      IDiskSegment<int, int> segment)
  {
    return deviceManager.DeviceExists(
        segment.SegmentId,
        DiskSegmentConstants.MultiPartDiskSegmentCategory,
        isCompressed: false);
  }
}
