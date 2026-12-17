using System.Collections.Concurrent;
using System.Text;
using ZoneTree.Exceptions;
using ZoneTree.Options;
using ZoneTree.Segments;
using ZoneTree.Segments.Disk;
using ZoneTree.Segments.InMemory;
using ZoneTree.Segments.MultiPart;
using ZoneTree.Segments.NullDisk;
using ZoneTree.WAL;

namespace ZoneTree.Core;

public sealed class ZoneTreeLoader<TKey, TValue>
{
  ZoneTreeOptions<TKey, TValue> Options { get; }

  ZoneTreeMeta ZoneTreeMeta;

  IMutableSegment<TKey, TValue> MutableSegment { get; set; }

  IReadOnlySegment<TKey, TValue>[] ReadOnlySegments;

  IDiskSegment<TKey, TValue> DiskSegment { get; set; }

  IReadOnlyList<IDiskSegment<TKey, TValue>> BottomSegments;

  long maximumSegmentId = 1;
  public ZoneTreeLoader(ZoneTreeOptions<TKey, TValue> options)
  {
    Options = options;
    Options.Validate();
  }

  public bool ZoneTreeMetaExists => ZoneTreeMetaWal<TKey, TValue>.Exists(Options);

  void LoadZoneTreeMeta()
  {
    ZoneTreeMeta = ZoneTreeMetaWal<TKey, TValue>
        .LoadZoneTreeMetaWithoutWalRecords(Options.RandomAccessDeviceManager);
    ValidateZoneTreeMeta();
  }

  void SetMaximumSegmentId(long newId)
  {
    maximumSegmentId = Math.Max(maximumSegmentId, newId);
  }

  void ValidateZoneTreeMeta()
  {
    var dbVersion = ZoneTreeMeta.DbVersion == null ? null : Version.Parse(ZoneTreeMeta.DbVersion);
    if (dbVersion == null || dbVersion < ZoneTreeInfo.MinimumDbVersion)
      throw new ExistingDatabaseVersionIsNotCompatibleException(dbVersion, ZoneTreeInfo.ProductVersion);

    if (Options.SkipMetadataTypeValidation)
      return;

    if (!string.Equals(
        ZoneTreeMeta.KeyType,
        typeof(TKey).SimplifiedFullName(),
        StringComparison.Ordinal))
      throw new TreeKeyTypeMismatchException(
          ZoneTreeMeta.KeyType,
          typeof(TKey).SimplifiedFullName());

    if (!string.Equals(
        ZoneTreeMeta.ValueType,
        typeof(TValue).SimplifiedFullName(),
        StringComparison.Ordinal))
      throw new TreeValueTypeMismatchException(
          ZoneTreeMeta.ValueType,
          typeof(TValue).SimplifiedFullName());

    if (!string.Equals(
        ZoneTreeMeta.ComparerType,
        Options.Comparer.GetType().SimplifiedFullName(),
        StringComparison.Ordinal))
      throw new TreeComparerMismatchException(
          ZoneTreeMeta.ComparerType,
          Options.Comparer.GetType().SimplifiedFullName());

    if (!string.Equals(
        ZoneTreeMeta.KeySerializerType,
        Options.KeySerializer.GetType().SimplifiedFullName(),
        StringComparison.Ordinal))
      throw new TreeKeySerializerTypeMismatchException(
          ZoneTreeMeta.KeySerializerType,
          Options.KeySerializer.GetType().SimplifiedFullName());

    if (!string.Equals(
        ZoneTreeMeta.ValueSerializerType,
        Options.ValueSerializer.GetType().SimplifiedFullName(),
        StringComparison.Ordinal))
      throw new TreeValueSerializerTypeMismatchException(
          ZoneTreeMeta.ValueSerializerType,
          Options.ValueSerializer.GetType().SimplifiedFullName());

  }

  void LoadZoneTreeMetaWal()
  {
    using var metaWal = new ZoneTreeMetaWal<TKey, TValue>(Options, false);
    var records = metaWal.GetRecordsOfGeneration(ZoneTreeMeta.MetaWalGeneration);
    var readOnlySegments = ZoneTreeMeta.ReadOnlySegments.ToList();
    var bottomSegments = ZoneTreeMeta.BottomSegments?.ToList() ?? new List<long>();
    var maximumOpIndex = ZoneTreeMeta.MaximumOpIndex;
    foreach (var record in records)
    {
      var segmentId = record.SegmentId;
      if (record.Operation != MetaWalOperation.EnqueueMaximumOpIndex)
        SetMaximumSegmentId(segmentId);
      switch (record.Operation)
      {
        case MetaWalOperation.NewMutableSegment:
          ZoneTreeMeta.MutableSegment = segmentId;
          break;
        case MetaWalOperation.NewDiskSegment:
          ZoneTreeMeta.DiskSegment = segmentId;
          break;
        case MetaWalOperation.EnqueueReadOnlySegment:
          readOnlySegments.Insert(0, segmentId);
          break;
        case MetaWalOperation.DequeueReadOnlySegment:
          if (readOnlySegments.Count == 0 ||
              readOnlySegments.Last() != segmentId)
            throw new WriteAheadLogCorruptionException(segmentId, null);
          readOnlySegments.RemoveAt(readOnlySegments.Count - 1);
          break;
        case MetaWalOperation.EnqueueBottomSegment:
          bottomSegments.Insert(0, segmentId);
          ZoneTreeMeta.DiskSegment = 0;
          break;
        case MetaWalOperation.DequeueBottomSegment:
          if (bottomSegments.Count == 0 ||
              bottomSegments.Last() != segmentId)
            throw new WriteAheadLogCorruptionException(segmentId, null);
          bottomSegments.RemoveAt(bottomSegments.Count - 1);
          break;
        case MetaWalOperation.ReplaceBottomSegment:
          if (record.Index < 0 || record.Index >= bottomSegments.Count)
            throw new WriteAheadLogCorruptionException(segmentId, null);
          bottomSegments[record.Index] = segmentId;
          break;
        case MetaWalOperation.DeleteBottomSegment:
          bottomSegments.Remove(segmentId);
          break;
        case MetaWalOperation.EnqueueMaximumOpIndex:
          maximumOpIndex = Math.Max(maximumOpIndex, record.SegmentId);
          break;
      }
    }
    ZoneTreeMeta.ReadOnlySegments = readOnlySegments;
    ZoneTreeMeta.BottomSegments = bottomSegments;
    ZoneTreeMeta.MaximumOpIndex = maximumOpIndex;
    metaWal.SaveMetadata(
        ZoneTreeMeta,
        ZoneTreeMeta.MutableSegment,
        ZoneTreeMeta.DiskSegment,
        readOnlySegments.ToArray(),
        bottomSegments.ToArray());
    ValidateSegmentOrder();
  }

  void ValidateSegmentOrder()
  {
    var index = long.MaxValue;
    foreach (var ros in ZoneTreeMeta.ReadOnlySegments)
    {
      if (index <= ros)
        throw new ZoneTreeMetaCorruptionException();
      index = ros;
    }
  }

  IWriteAheadLog<TKey, TValue> LoadMutableSegment(long maximumOpIndex,
      bool collectGarbage)
  {
    var loader = new MutableSegmentLoader<TKey, TValue>(Options);
    MutableSegment = loader
        .LoadMutableSegment(
            ZoneTreeMeta.MutableSegment,
            maximumOpIndex,
            collectGarbage,
            out var wal);
    return wal;
  }

  void SeparateMutableSegmentFromReadOnlySegments()
  {
    // MoveMutableSegmentForward records EnqueueReadOnlySegment and
    // NewMutableSegment separately. A crash between them leaves the mutable
    // segment id in the read-only segments. That WAL belongs to the read-only
    // segment now, so continue with an empty mutable segment under a new id.
    if (!ZoneTreeMeta.ReadOnlySegments.Contains(ZoneTreeMeta.MutableSegment))
      return;

    SetMaximumSegmentId(maximumSegmentId + 1);
    ZoneTreeMeta.MutableSegment = maximumSegmentId;

    // Persist the new id before the mutable segment writes to its WAL.
    // Otherwise a later load could pick another id and orphan that WAL.
    using var metaWal = new ZoneTreeMetaWal<TKey, TValue>(Options, false);
    metaWal.SaveMetadata(
        ZoneTreeMeta,
        ZoneTreeMeta.MutableSegment,
        ZoneTreeMeta.DiskSegment,
        ZoneTreeMeta.ReadOnlySegments.ToArray(),
        ZoneTreeMeta.BottomSegments?.ToArray() ?? Array.Empty<long>());
  }

  void SaveMaximumOpIndex(long maximumOpIndex)
  {
    if (maximumOpIndex <= ZoneTreeMeta.MaximumOpIndex)
      return;

    // Operation indexes are compared per key by consumers such as replication.
    // Persist the producer high-water mark before loaded segment WALs can be
    // removed or compacted, so a later write for the same key cannot restart
    // with a lower operation index. A clean close saves it, so only a load
    // after a crash finds a higher one in the segment WALs.
    ZoneTreeMeta.MaximumOpIndex = maximumOpIndex;
    using var metaWal = new ZoneTreeMetaWal<TKey, TValue>(Options, false);
    metaWal.SaveMetadata(
        ZoneTreeMeta,
        ZoneTreeMeta.MutableSegment,
        ZoneTreeMeta.DiskSegment,
        ZoneTreeMeta.ReadOnlySegments.ToArray(),
        ZoneTreeMeta.BottomSegments?.ToArray() ?? Array.Empty<long>());
  }

  /// <summary>
  /// A move records the segment that follows the mutable one ahead of time, with the mutable
  /// segment as read-only. A tree that closed or crashed before it wrote to that segment
  /// reopens with it empty among the read-only segments. A move never makes an empty segment
  /// read-only, and an empty one holds nothing, so it goes: the metadata first, then its WAL.
  /// </summary>
  void DropEmptyReadOnlySegments()
  {
    if (Array.TrueForAll(ReadOnlySegments, segment => segment.Length != 0))
      return;
    var empty = Array.FindAll(ReadOnlySegments, segment => segment.Length == 0);
    ReadOnlySegments = Array.FindAll(ReadOnlySegments, segment => segment.Length != 0);
    ZoneTreeMeta.ReadOnlySegments = ReadOnlySegments.Select(segment => segment.SegmentId).ToArray();
    using (var metaWal = new ZoneTreeMetaWal<TKey, TValue>(Options, false))
    {
      metaWal.SaveMetadata(
          ZoneTreeMeta,
          ZoneTreeMeta.MutableSegment,
          ZoneTreeMeta.DiskSegment,
          ZoneTreeMeta.ReadOnlySegments.ToArray(),
          ZoneTreeMeta.BottomSegments?.ToArray() ?? Array.Empty<long>());
    }
    foreach (var segment in empty)
      segment.Drop();
  }

  long LoadReadOnlySegments()
  {
    long maximumOpIndex = 0;
    var segments = ZoneTreeMeta.ReadOnlySegments;
    var map = new ConcurrentDictionary<long, IReadOnlySegment<TKey, TValue>>();

    var loader = new ReadOnlySegmentLoader<TKey, TValue>(Options);
    Parallel.ForEach(segments, (segment) =>
    {
      var ros = loader.LoadReadOnlySegment(segment);
      map.TryAdd(segment, ros);
    });
    foreach (var ros in map.Values)
    {
      maximumOpIndex = Math.Max(ros.MaximumOpIndex, maximumOpIndex);
    }
    ReadOnlySegments = segments.Select(x => map[x]).ToArray();
    return maximumOpIndex;
  }

  void LoadDiskSegment()
  {
    var segmentId = ZoneTreeMeta.DiskSegment;
    if (segmentId == 0)
    {
      DiskSegment = new NullDiskSegment<TKey, TValue>();
      return;
    }
    DiskSegment = DiskSegmentFactory.CreateDiskSegment(segmentId, Options);
  }

  void LoadBottomSegments()
  {
    var segments = ZoneTreeMeta.BottomSegments;
    var map = new ConcurrentDictionary<long, IDiskSegment<TKey, TValue>>();

    Parallel.ForEach(segments, (segmentId) =>
    {
      var ds = DiskSegmentFactory.CreateDiskSegment(segmentId, Options);
      map.AddOrUpdate(segmentId, ds, (_, _) => ds);
    });
    BottomSegments = segments.Select(x => map[x]).ToArray();
  }

  /// <summary>
  /// The highest segment id in the names of the files of the data directory. A crash can leave the
  /// files of a segment that no metadata refers to, such as the output of an unfinished merge; a new
  /// segment with its id would write into them.
  /// </summary>
  long ReadMaximumSegmentIdOfFiles()
  {
    var deviceManager = Options.RandomAccessDeviceManager;
    var directory = Path.GetDirectoryName(deviceManager.GetFilePath(0, ".json"));
    var files = deviceManager.FileStreamProvider;
    if (string.IsNullOrEmpty(directory) || !files.DirectoryExists(directory))
      return 0;
    long maximumId = 0;
    foreach (var path in files.GetFiles(directory))
    {
      var name = Path.GetFileName(path);
      var digits = 0;
      while (digits < name.Length && name[digits] >= '0' && name[digits] <= '9')
        ++digits;
      if (digits == 0 || digits == name.Length || name[digits] != '.')
        continue;
      if (long.TryParse(name.AsSpan(0, digits), System.Globalization.NumberStyles.None,
          System.Globalization.CultureInfo.InvariantCulture, out var id))
        maximumId = Math.Max(maximumId, id);
    }
    return maximumId;
  }

  void SetMaximumId()
  {
    SetMaximumSegmentId(ReadMaximumSegmentIdOfFiles());
    SetMaximumSegmentId(ZoneTreeMeta.MutableSegment);
    SetMaximumSegmentId(ZoneTreeMeta.DiskSegment);
    SetMaximumSegmentId(MultiPartDiskSegment<TKey, TValue>
        .ReadMaximumSegmentId(ZoneTreeMeta.DiskSegment, Options.RandomAccessDeviceManager));
    var ros = ZoneTreeMeta.ReadOnlySegments;
    var maximumId = ros.Count > 0 ? ros[0] : 0;
    SetMaximumSegmentId(maximumId);
    // Merges of the disk segment and of the bottom segments, and ingested segments, take ids at the
    // same time, so the parts of an older bottom segment can have higher ids than a newer one:
    // every bottom segment's parts are read.
    foreach (var bottomSegmentId in ZoneTreeMeta.BottomSegments)
    {
      SetMaximumSegmentId(bottomSegmentId);
      SetMaximumSegmentId(MultiPartDiskSegment<TKey, TValue>
          .ReadMaximumSegmentId(bottomSegmentId, Options.RandomAccessDeviceManager));
    }
  }

  /// <summary>
  /// Moves a database of an older storage format version, which this version reads, to
  /// the current one.
  /// </summary>
  void UpdateDbVersion()
  {
    if (Version.Parse(ZoneTreeMeta.DbVersion) >= ZoneTreeInfo.DbVersion)
      return;
    ZoneTreeMeta.DbVersion = ZoneTreeInfo.DbVersion.ToString();
    using var metaWal = new ZoneTreeMetaWal<TKey, TValue>(Options, false);
    metaWal.SaveMetadata(
        ZoneTreeMeta,
        ZoneTreeMeta.MutableSegment,
        ZoneTreeMeta.DiskSegment,
        ZoneTreeMeta.ReadOnlySegments.ToArray(),
        ZoneTreeMeta.BottomSegments?.ToArray() ?? Array.Empty<long>());
  }

  public ZoneTree<TKey, TValue> LoadZoneTree()
  {
    LoadZoneTreeMeta();
    LoadZoneTreeMetaWal();
    SetMaximumId();
    SeparateMutableSegmentFromReadOnlySegments();
    var maximumOpIndex = Math.Max(ZoneTreeMeta.MaximumOpIndex, LoadReadOnlySegments());
    DropEmptyReadOnlySegments();
    bool collectGarbage = Options.EnableSingleSegmentGarbageCollection && !ZoneTreeMeta.HasDiskSegment && ReadOnlySegments.Length == 0;
    var mutableSegmentWal = LoadMutableSegment(maximumOpIndex, collectGarbage);
    SaveMaximumOpIndex(MutableSegment.OpIndexProvider.LastId);
    if (collectGarbage)
    {
      var len = MutableSegment.Length;
      if (mutableSegmentWal.InitialLength != MutableSegment.Length)
      {
        var keys = new TKey[len];
        var values = new TValue[len];
        var iterator = MutableSegment.GetSeekableIterator();
        var i = 0;
        while (iterator.Next())
        {
          keys[i] = iterator.CurrentKey;
          values[i++] = iterator.CurrentValue;
        }
        mutableSegmentWal.ReplaceWriteAheadLog(keys, values);
      }
    }
    LoadDiskSegment();
    LoadBottomSegments();

    if (mutableSegmentWal is ZoneTree.WAL.ISharedWriteAheadLogCoordinator sharedWal)
      sharedWal.CompleteRecovery(ReadOnlySegments.Select(segment => segment.SegmentId)
          .Append(MutableSegment.SegmentId).ToArray());
    UpdateDbVersion();

    var zoneTree = new ZoneTree<TKey, TValue>(Options, ZoneTreeMeta,
        ReadOnlySegments, MutableSegment, DiskSegment, BottomSegments, maximumSegmentId);
    return zoneTree;
  }
}
