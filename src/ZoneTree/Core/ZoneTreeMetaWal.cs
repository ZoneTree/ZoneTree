using System;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using ZoneTree.Exceptions;
using ZoneTree.Options;
using ZoneTree.Segments.RandomAccess;
using ZoneTree.Serializers;

namespace ZoneTree.Core;

public sealed class ZoneTreeMetaWal<TKey, TValue> : IDisposable
{
  readonly Lock SyncRoot = new();

  const CompressionMethod MetaWalCompressionMethod = CompressionMethod.None;

  const int MetaWalCompressionLevel = 0;

  const int ZoneTreeMetaId = 0;

  const string MetaWalCategory = ".meta.wal";

  const string MetaFileCategory = ".json";

  IRandomAccessDevice Device { get; set; }

  public ZoneTreeOptions<TKey, TValue> Options { get; }

  public bool IsReadOnly { get; }

  // The generation of the records that this WAL appends.
  long Generation;

  Action PendingMetadataSave;

  public ZoneTreeMetaWal(ZoneTreeOptions<TKey, TValue> options, bool isReadOnly, long generation = 0)
  {
    Options = options;
    IsReadOnly = isReadOnly;
    Generation = generation;
    if (IsReadOnly)
    {
      Device = Options
          .RandomAccessDeviceManager
          .GetReadOnlyDevice(
              ZoneTreeMetaId,
              MetaWalCategory,
              isCompressed: false,
              compressionBlockSize: 0,
              MetaWalCompressionMethod,
              MetaWalCompressionLevel);
    }
    else
    {

      Device = Options
          .RandomAccessDeviceManager
          .CreateWritableDevice(
              ZoneTreeMetaId,
              MetaWalCategory,
              isCompressed: false,
              compressionBlockSize: 0,
              deleteIfExists: false,
              backupIfDelete: false,
              MetaWalCompressionMethod,
              MetaWalCompressionLevel);
    }
  }

  public static bool Exists(ZoneTreeOptions<TKey, TValue> options)
  {
    return options
        .RandomAccessDeviceManager
        .DeviceExists(
            ZoneTreeMetaId,
            MetaFileCategory, false);

  }

  public void EnqueueMaximumOpIndex(long maximumOpIndex)
  {
    var record = new MetaWalRecord
    {
      Operation = MetaWalOperation.EnqueueMaximumOpIndex,
      SegmentId = maximumOpIndex
    };
    AppendRecord(record);
  }

  public void EnqueueReadOnlySegment(long segmentId)
  {
    var record = new MetaWalRecord
    {
      Operation = MetaWalOperation.EnqueueReadOnlySegment,
      SegmentId = segmentId
    };
    AppendRecord(record);
  }

  public void DequeueReadOnlySegment(long segmentId)
  {
    var record = new MetaWalRecord
    {
      Operation = MetaWalOperation.DequeueReadOnlySegment,
      SegmentId = segmentId
    };
    AppendRecord(record);
  }

  public void NewMutableSegment(long segmentId)
  {
    var record = new MetaWalRecord
    {
      Operation = MetaWalOperation.NewMutableSegment,
      SegmentId = segmentId
    };
    AppendRecord(record);
  }

  public void NewDiskSegment(long segmentId)
  {
    var record = new MetaWalRecord
    {
      Operation = MetaWalOperation.NewDiskSegment,
      SegmentId = segmentId
    };
    AppendRecord(record);
  }

  /// <summary>
  /// Records that a merged segment that outgrew the disk segment joins the bottom segments as the
  /// newest, and that the disk segment empties: one record, so no crash leaves the disk segment
  /// next to the segment that reused its parts.
  /// </summary>
  public void EnqueueBottomSegment(long segmentId)
  {
    var record = new MetaWalRecord
    {
      Operation = MetaWalOperation.EnqueueBottomSegment,
      SegmentId = segmentId
    };
    AppendRecord(record);
  }

  public void DequeueBottomSegment(long segmentId)
  {
    var record = new MetaWalRecord
    {
      Operation = MetaWalOperation.DequeueBottomSegment,
      SegmentId = segmentId
    };
    AppendRecord(record);
  }

  /// <summary>
  /// Records that a bottom segments merge's segment takes the place of the bottom segment at the
  /// index, the oldest it merged, whose parts it reused: one record, so no crash leaves both.
  /// </summary>
  public void ReplaceBottomSegment(long segmentId, int index)
  {
    var record = new MetaWalRecord
    {
      Operation = MetaWalOperation.ReplaceBottomSegment,
      SegmentId = segmentId,
      Index = index
    };
    AppendRecord(record);
  }

  public void DeleteBottomSegment(long segmentId)
  {
    var record = new MetaWalRecord
    {
      Operation = MetaWalOperation.DeleteBottomSegment,
      SegmentId = segmentId
    };
    AppendRecord(record);
  }

  /// <summary>
  /// Tells whether the metadata file holds everything: the meta WAL has no records and no
  /// metadata save waits for its directory sync. False after this WAL is disposed.
  /// </summary>
  internal bool IsMetadataComplete
  {
    get
    {
      lock (SyncRoot)
        return Device != null && PendingMetadataSave == null && Device.Length == 0;
    }
  }

  /// <summary>Tells whether this WAL is disposed.</summary>
  internal bool IsDisposed
  {
    get
    {
      lock (SyncRoot)
        return Device == null;
    }
  }

  public void ClearContent()
  {
    Device.ClearContent();
  }

  public void DeleteFile()
  {
    Device.Delete();
  }

  public void Dispose()
  {
    if (IsReadOnly)
    {
      Options
          .RandomAccessDeviceManager
          .RemoveReadOnlyDevice(ZoneTreeMetaId, MetaWalCategory);
    }
    else
    {
      Options
          .RandomAccessDeviceManager
          .RemoveWritableDevice(ZoneTreeMetaId, MetaWalCategory);
    }
    Device?.Dispose();
    Device = null;
  }

  void AppendRecord(in MetaWalRecord record)
  {
    lock (SyncRoot)
    {
      CompletePendingMetadataSave();
      var stamped = record;
      stamped.Generation = unchecked((uint)Generation);
      stamped.Checksum = stamped.CreateChecksum();
      var bytes = BinarySerializerHelper.ToByteArray(stamped);
      Device.AppendBytesReturnPosition(bytes);
    }
  }

  public unsafe IReadOnlyList<MetaWalRecord> GetAllRecords()
  {
    var len = Device.Length;
    if (len > int.MaxValue)
      throw new DataIsTooBigToLoadAtOnceException(len, int.MaxValue);
    var bytes = Device.GetBytes(0, (int)len);
    var list = new List<MetaWalRecord>();
    var off = 0;
    // A power loss can leave a partial record at the end of the file.
    while (off + sizeof(MetaWalRecord) <= len)
    {
      var record = BinarySerializerHelper.FromByteArray<MetaWalRecord>(bytes, off);
      list.Add(record);
      off += sizeof(MetaWalRecord);
    }
    return list;
  }

  /// <summary>
  /// Returns the records that the metadata of the given generation does not include.
  /// </summary>
  /// <remarks>
  /// A power loss can leave records of an older generation, which the metadata
  /// includes, and an invalid last record, whose append was not synced.
  /// </remarks>
  /// <exception cref="ZoneTreeMetaCorruptionException">
  /// A record of this generation follows an invalid record. Each append is
  /// synced, so a power loss cannot explain it. Or a record is newer than the
  /// metadata, so the metadata that the record follows is lost.
  /// </exception>
  public IReadOnlyList<MetaWalRecord> GetRecordsOfGeneration(long generation)
  {
    var records = GetAllRecords();
    var list = new List<MetaWalRecord>(records.Count);
    var foundInvalidRecord = false;
    foreach (var record in records)
    {
      if (record.Checksum != record.CreateChecksum())
      {
        foundInvalidRecord = true;
        continue;
      }
      if (record.Generation < unchecked((uint)generation))
        continue;
      if (foundInvalidRecord || record.Generation > unchecked((uint)generation))
        throw new ZoneTreeMetaCorruptionException();
      list.Add(record);
    }
    return list;
  }

  public void SaveMetadata(
      ZoneTreeMeta zoneTreeMeta,
      long mutableSegment,
      long diskSegment,
      long[] readOnlySegments,
      long[] bottomSegments,
      bool createNew = false)
  {
    lock (SyncRoot)
      CompletePendingMetadataSave();
    string productVersion = ZoneTreeInfo.ProductVersion.ToString();
    // The type names come from the options, so a tree opened with renamed types
    // (SkipMetadataTypeValidation) saves the new names.
    var keyType = typeof(TKey).SimplifiedFullName();
    var valueType = typeof(TValue).SimplifiedFullName();
    var comparerType = Options.Comparer.GetType().SimplifiedFullName();
    var keySerializerType = Options.KeySerializer.GetType().SimplifiedFullName();
    var valueSerializerType = Options.ValueSerializer.GetType().SimplifiedFullName();
    var newZoneTreeMeta = new ZoneTreeMeta
    {
      Version = productVersion,
      DbVersion = zoneTreeMeta.DbVersion,
      KeyType = keyType,
      ValueType = valueType,
      ComparerType = comparerType,
      KeyHasherType = Options.KeyHasher?.GetType().SimplifiedFullName(),
      DiskSegment = diskSegment,
      ReadOnlySegments = readOnlySegments,
      MutableSegment = mutableSegment,
      KeySerializerType = keySerializerType,
      ValueSerializerType = valueSerializerType,
      WriteAheadLogOptions = Options.WriteAheadLogOptions,
      DiskSegmentOptions = Options.DiskSegmentOptions,
      MutableSegmentMaxItemCount = Options.MutableSegmentMaxItemCount,
      MutableSegmentBloomFilterBitsPerItem =
          Options.MutableSegmentBloomFilterBitsPerItem,
      DiskSegmentMaxItemCount = Options.DiskSegmentMaxItemCount,
      BottomSegments = bottomSegments,
      MaximumOpIndex = zoneTreeMeta.MaximumOpIndex,
      MetaWalGeneration = zoneTreeMeta.MetaWalGeneration,
    };

    var deviceManager = Options.RandomAccessDeviceManager;
    var metaFilePath = deviceManager.GetFilePath(0, MetaFileCategory);

    // An unchanged tree must not write to the disk. The generation only fences the
    // records of the meta WAL, so an empty one needs no new generation. A meta WAL with
    // content can hold stale records or a torn tail, which the save below clears.
    if (!createNew &&
        Device.Length == 0 &&
        deviceManager.FileStreamProvider.ReadAllBytes(metaFilePath).AsSpan()
            .SequenceEqual(JsonSerializeToUtf8Bytes(newZoneTreeMeta)))
      return;

    ++newZoneTreeMeta.MetaWalGeneration;
    var bytes = JsonSerializeToUtf8Bytes(newZoneTreeMeta);

    if (createNew)
    {
      deviceManager
          .FileStreamProvider
          .GetDurableFileWriter()
          .WriteNewFile(metaFilePath, bytes);
    }
    else
    {
      deviceManager
          .FileStreamProvider
          .GetDurableFileWriter()
          .WriteAllBytes(metaFilePath, bytes);
    }
    lock (SyncRoot)
    {
      // Keep the old WAL until the rename is durable. If that sync fails, the
      // next metadata append must finish this save before using a new generation.
      PendingMetadataSave = () =>
      {
        Generation = newZoneTreeMeta.MetaWalGeneration;
        zoneTreeMeta.MetaWalGeneration = newZoneTreeMeta.MetaWalGeneration;
        // The durable snapshot includes these records; clearing needs no fsync.
        ClearContent();
        zoneTreeMeta.Version = productVersion;
        zoneTreeMeta.KeyType = keyType;
        zoneTreeMeta.ValueType = valueType;
        zoneTreeMeta.ComparerType = comparerType;
        zoneTreeMeta.KeySerializerType = keySerializerType;
        zoneTreeMeta.ValueSerializerType = valueSerializerType;
        zoneTreeMeta.MutableSegment = mutableSegment;
        zoneTreeMeta.DiskSegment = diskSegment;
        zoneTreeMeta.ReadOnlySegments = readOnlySegments;
        zoneTreeMeta.BottomSegments = bottomSegments;
        zoneTreeMeta.WriteAheadLogOptions = Options.WriteAheadLogOptions;
        zoneTreeMeta.DiskSegmentOptions = Options.DiskSegmentOptions;
        zoneTreeMeta.MutableSegmentMaxItemCount = Options.MutableSegmentMaxItemCount;
        zoneTreeMeta.KeyHasherType = Options.KeyHasher?.GetType().SimplifiedFullName();
        zoneTreeMeta.MutableSegmentBloomFilterBitsPerItem =
            Options.MutableSegmentBloomFilterBitsPerItem;
        zoneTreeMeta.DiskSegmentMaxItemCount = Options.DiskSegmentMaxItemCount;
      };
      CompletePendingMetadataSave();
    }
  }

  // Called under SyncRoot. A failed directory sync has an uncertain rename
  // outcome, so do not stamp more records until that outcome is made durable.
  void CompletePendingMetadataSave()
  {
    var complete = PendingMetadataSave;
    if (complete == null)
      return;
    Options.RandomAccessDeviceManager.SyncDirectory();
    PendingMetadataSave = null;
    complete();
  }

  public static ZoneTreeMeta LoadZoneTreeMetaWithoutWalRecords(
      IRandomAccessDeviceManager deviceManager)
  {
    using var device = deviceManager
        .GetReadOnlyDevice(
            ZoneTreeMetaId,
            MetaFileCategory,
            isCompressed: false,
            compressionBlockSize: 0,
            MetaWalCompressionMethod,
            MetaWalCompressionLevel);

    if (device.Length > int.MaxValue)
      throw new DataIsTooBigToLoadAtOnceException(device.Length, int.MaxValue);
    var bytes = device.GetBytes(0, (int)device.Length);
    device.Close();
    deviceManager.RemoveReadOnlyDevice(device.SegmentId, MetaFileCategory);
    var meta = JsonDeserialize(bytes.Span);
    return meta;
  }

  private static byte[] JsonSerializeToUtf8Bytes(ZoneTreeMeta meta)
  {
    return JsonSerializer.SerializeToUtf8Bytes(
        meta,
        ZoneTreeMetaSourceGenerationContext.Default.ZoneTreeMeta);
  }

  private static ZoneTreeMeta JsonDeserialize(byte[] bytes)
  {
    return JsonSerializer.Deserialize<ZoneTreeMeta>(bytes, ZoneTreeMetaSourceGenerationContext.Default.ZoneTreeMeta);
  }

  private static ZoneTreeMeta JsonDeserialize(ReadOnlySpan<byte> bytes)
  {
    return JsonSerializer.Deserialize<ZoneTreeMeta>(bytes, ZoneTreeMetaSourceGenerationContext.Default.ZoneTreeMeta);
  }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ZoneTreeMeta))]
internal sealed partial class ZoneTreeMetaSourceGenerationContext : JsonSerializerContext
{
}

public enum MetaWalOperation
{
  EnqueueReadOnlySegment,
  DequeueReadOnlySegment,
  NewMutableSegment,
  NewDiskSegment,
  EnqueueBottomSegment,
  DequeueBottomSegment,
  ReplaceBottomSegment,
  DeleteBottomSegment,
  EnqueueMaximumOpIndex,
}

[StructLayout(LayoutKind.Sequential)]
public struct MetaWalRecord : IEquatable<MetaWalRecord>
{
  public MetaWalOperation Operation;

  // The five fields fill 24 bytes without padding.
  public uint Generation;

  public long SegmentId;

  public int Index;

  public uint Checksum;

  public readonly uint CreateChecksum()
  {
    Span<byte> bytes = stackalloc byte[2 * sizeof(int) + sizeof(long) + sizeof(int)];
    BinaryPrimitives.WriteInt32LittleEndian(bytes, (int)Operation);
    BinaryPrimitives.WriteUInt32LittleEndian(bytes[sizeof(int)..], Generation);
    BinaryPrimitives.WriteInt64LittleEndian(bytes[(2 * sizeof(int))..], SegmentId);
    BinaryPrimitives.WriteInt32LittleEndian(bytes[(2 * sizeof(int) + sizeof(long))..], Index);
    return unchecked((uint)XxHash3.HashToUInt64(bytes));
  }

  public override bool Equals(object obj)
  {
    return obj is MetaWalRecord record && Equals(record);
  }

  public bool Equals(MetaWalRecord other)
  {
    return Operation == other.Operation &&
           Generation == other.Generation &&
           SegmentId == other.SegmentId &&
           Index == other.Index &&
           Checksum == other.Checksum;
  }

  public override int GetHashCode()
  {
    return HashCode.Combine(Operation, Generation, SegmentId, Index, Checksum);
  }

  public static bool operator ==(MetaWalRecord left, MetaWalRecord right)
  {
    return left.Equals(right);
  }

  public static bool operator !=(MetaWalRecord left, MetaWalRecord right)
  {
    return !(left == right);
  }
}
