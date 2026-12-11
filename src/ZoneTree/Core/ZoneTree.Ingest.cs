using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Logging;
using ZoneTree.Options;
using ZoneTree.Segments;
using ZoneTree.Segments.Disk;
using ZoneTree.Segments.InMemory;
using ZoneTree.Segments.MultiPart;
using ZoneTree.Segments.NullDisk;

namespace ZoneTree.Core;

/// <summary>
/// Ingest segments: the writes of a large transaction, which skip the write ahead log and the mutable
/// segment, and which its commit merges into the disk segment like a read-only segment, reusing the
/// parts of the disk segment they do not overlap. The transactional tree decides when that is
/// correct; see MvccZoneTree.PrepareIngest.
/// </summary>
public sealed partial class ZoneTree<TKey, TValue>
{
  /// <summary>
  /// The ingest segments of the running large transactions, read before every other segment.
  /// Replaced as a whole under the segment lock, so a reader walks one array without locks.
  /// </summary>
  volatile IngestSegment<TKey, TValue>[] IngestSegments = [];


  /// <summary>
  /// True if the current thread merges into the disk segment: a merge of read-only segments or an
  /// ingest holds the long merger lock, such as while it raises a disk segment event. The lock is
  /// reentrant, so an ingest merge on this thread would merge the disk segment that the outer merge
  /// replaces, and the outer merge would publish its segment over the ingested one.
  /// </summary>
  internal bool IsMergingOnCurrentThread => LongMergerLock.IsHeldByCurrentThread;

  /// <summary>
  /// Creates an ingest segment and adds it to the segments that reads visit, before all others.
  /// </summary>
  internal IngestSegment<TKey, TValue> AddIngestSegment()
  {
    var segment = new IngestSegment<TKey, TValue>(Options);
    lock (SegmentLock)
      IngestSegments = [.. IngestSegments, segment];
    // An iterator that refreshes itself reads the new segment, as it reads a new mutable segment.
    foreach (var iterator in OpenIterators.Values)
    {
      if (iterator.AutoRefresh)
        iterator.RequireRefresh();
    }
    return segment;
  }

  /// <summary>
  /// Removes an ingest segment from the segments that reads visit. An iterator that holds it
  /// keeps reading it.
  /// </summary>
  internal void RemoveIngestSegment(IngestSegment<TKey, TValue> segment)
  {
    lock (SegmentLock)
      IngestSegments = Array.FindAll(IngestSegments, x => !ReferenceEquals(x, segment));
  }

  /// <summary>
  /// Finds the smallest key at or after the given one in the mutable and read-only segments: the
  /// segments that reads visit before the disk segment, except the ingest segments.
  /// </summary>
  /// <remarks>
  /// The segments are read in the order <see cref="VisitSegments{TVisitor}"/> reads them, so a record
  /// that moves forward meanwhile is still found. A record that a merge moves into the disk segment
  /// meanwhile can be missed: an ingest merges with the disk segment, which then holds it.
  /// </remarks>
  internal bool TryFindFirstKeyAboveDiskSegment(in TKey key, out TKey first)
  {
    var finder = new FirstKeyFinder(Options.Comparer);
    MutableSegment.Visit(in key, ref finder);
    foreach (var segment in ReadOnlySegmentQueue.Items)
      VisitSeekableSegment(segment.GetSeekableIterator(), in key, ref finder);
    first = finder.First;
    return finder.IsFound;
  }

  /// <summary>
  /// Keeps the smallest first record of the segments visited.
  /// </summary>
  struct FirstKeyFinder(IRefComparer<TKey> comparer) : ISegmentRecordVisitor<TKey, TValue>
  {
    public bool IsFound;

    public TKey First;

    public SegmentVisitAction Visit(in TKey key, in TValue value)
    {
      if (!IsFound || comparer.Compare(in key, in First) < 0)
      {
        First = key;
        IsFound = true;
      }
      return SegmentVisitAction.NextSegment;
    }
  }

  /// <summary>
  /// A disk segment merged from the disk segment and an ingest run, which no metadata refers to yet.
  /// Its preparation holds the long merger lock until <see cref="ReleaseIngestMerge"/>, so the disk
  /// segment it merged stays the disk segment until it is attached or dropped.
  /// </summary>
  internal sealed class IngestMerge
  {
    internal IDiskSegment<TKey, TValue> NewDiskSegment;

    internal IDiskSegment<TKey, TValue> OldDiskSegment;

    /// <summary>
    /// The parts the new segment appended without writing them: the reused parts of the old disk
    /// segment, and the parts written from the run on several threads.
    /// </summary>
    internal HashSet<long> AppendedPartIds;

    /// <summary>
    /// The parts written from the run on several threads.
    /// </summary>
    internal HashSet<long> WrittenPartIds;

    /// <summary>
    /// Set before the attach writes its meta WAL record. From then on the record may be on the disk,
    /// so the new segment's files stay even if the attach fails.
    /// </summary>
    internal bool IsAttaching;

    internal bool IsAttached;

    internal bool HoldsMergerLock;
  }

  /// <summary>
  /// Merges sorted, distinct records into the disk segment through the merge of read-only segments,
  /// as its newest segment: the parts of the disk segment that the records do not overlap are reused,
  /// and the records after the last stored key are written as parts on several threads. The new
  /// segment's files and the directory are synced, and its creation is raised. Takes the long merger
  /// lock, so the merge waits for a running merge of the disk segment and a later one waits for
  /// <see cref="ReleaseIngestMerge"/>.
  /// </summary>
  /// <remarks>
  /// The merge filter sees the records as versions of an active transaction, so it keeps them, and
  /// it drops the garbage of the parts it rewrites as any merge does. Nothing it merged is newly
  /// durable: the newest merged segment id is 0.
  /// </remarks>
  internal IngestMerge MergeIntoDiskSegment(TKey[] keys, TValue[] values, int count)
  {
    LongMergerLock.Enter();
    try
    {
      var oldDiskSegment = DiskSegment;
      var hasBottomSegments = !BottomSegmentQueue.IsEmpty;
      var run = new IngestRun<TKey, TValue>(keys, values, count);
      var mergingSegments = new List<ISeekableIterator<TKey, TValue>> { run };
      if (oldDiskSegment is not NullDiskSegment<TKey, TValue>)
        mergingSegments.Add(oldDiskSegment.GetSeekableIterator());
      using IDiskSegmentCreator<TKey, TValue> diskSegmentCreator =
          Options.DiskSegmentOptions.Mode == DiskSegmentMode.MultiPartDiskSegment ?
          new MultiPartDiskSegmentCreator<TKey, TValue>(Options, IncrementalIdProvider) :
          new DiskSegmentCreator<TKey, TValue>(Options, IncrementalIdProvider);
      IDiskSegment<TKey, TValue> newDiskSegment;
      try
      {
        var mergeFilter = Options.MergeFilterFactory?.Invoke(new MergeFilterContext
        {
          IncludesOldestRecords = !hasBottomSegments,
          NewestMergedSegmentId = 0,
        });
        var dropCount = 0;
        var skipCount = 0;
        MergeSegments(
            mergingSegments, oldDiskSegment, hasBottomSegments, mergeFilter, diskSegmentCreator,
            static _ => false, run, ref dropCount, ref skipCount);
        newDiskSegment = diskSegmentCreator.CreateReadOnlyDiskSegment();
        if (Logger.IsEnabled(ZoneTreeLogLevel.Trace))
          Logger.LogTrace($"An ingest of {count} records merged into the disk segment: it rewrote {dropCount} of {dropCount + skipCount} parts.");
      }
      catch
      {
        DropFailedIngestMerge(diskSegmentCreator, run.WrittenParts);
        throw;
      }
      var merge = new IngestMerge
      {
        NewDiskSegment = newDiskSegment,
        OldDiskSegment = oldDiskSegment,
        AppendedPartIds = diskSegmentCreator.AppendedPartSegmentIds,
        WrittenPartIds = run.WrittenPartIds,
        HoldsMergerLock = true,
      };
      try
      {
        // Like a merge output: the file names must survive before metadata refers to them.
        Options.RandomAccessDeviceManager.SyncDirectory();
        newDiskSegment.DropFailureReporter = ReportDropFailure;
        // Before the segment is published, as a merge raises it. The commit has not begun, so a
        // handler runs outside the commit locks; a commit that fails, such as by a conflict, drops
        // the segment without activating it.
        OnDiskSegmentCreated?.Invoke(this, newDiskSegment, false);
      }
      catch
      {
        DropUnattachedIngestMerge(merge);
        throw;
      }
      return merge;
    }
    catch
    {
      LongMergerLock.Exit();
      throw;
    }
  }

  /// <summary>
  /// Writes the rest of an ingest run as parts on several threads and appends them, when only the
  /// run has records left and they are many. The merge filter would keep each of them: they are
  /// versions of an active transaction and its status record.
  /// </summary>
  bool TryAppendIngestRunAsParts(IngestRun<TKey, TValue> run, IDiskSegmentCreator<TKey, TValue> creator)
  {
    if (creator is not MultiPartDiskSegmentCreator<TKey, TValue> multiPartCreator)
      return false;
    var start = run.CurrentIndex;
    var count = run.Count - start;
    // Parts hold the record counts the disk segment options give parts, so a later merge reuses
    // them: it rewrites a part of MinimumRecordCount records or fewer. Smaller parts would make
    // every merge after the ingest rewrite them. The parts are written in parallel.
    var minimumPartLength = Options.DiskSegmentOptions.MinimumRecordCount;
    var maximumPartLength = Options.DiskSegmentOptions.MaximumRecordCount;
    if (count < 2L * (minimumPartLength + 1))
      return false;
    // The most parts that each hold more than MinimumRecordCount records, and the fewest that each
    // hold at most MaximumRecordCount.
    var mostPartCount = count / (minimumPartLength + 1);
    var fewestPartCount = (int)((count + (long)maximumPartLength - 1) / maximumPartLength);
    int partCount;
    int[] bounds;
    if (fewestPartCount <= mostPartCount)
    {
      // Parts of equal length, as short as a reused part may be. A merge that rewrites a part
      // carries its last records, fewer than MinimumRecordCount, into the next part, and cuts a
      // part that grows past MaximumRecordCount in its middle. A next part with room for them
      // ends the rewrite at its end; one without room shifts the records of every later part,
      // so after an ingest of parts of MaximumRecordCount records, the first merge would rewrite
      // every part after the first one it touched. The count no longer depends on the machine.
      partCount = mostPartCount;
      bounds = new int[partCount + 1];
      for (var i = 0; i <= partCount; ++i)
        bounds[i] = start + (int)((long)count * i / partCount);
    }
    else
    {
      // A maximum less than about twice the minimum can leave no equal length in between, and
      // equal parts of MaximumRecordCount records or fewer would hold too few to reuse. Then the
      // parts hold MaximumRecordCount records, except the last, which holds the rest.
      partCount = fewestPartCount;
      bounds = new int[partCount + 1];
      for (var i = 0; i <= partCount; ++i)
        bounds[i] = start + (int)Math.Min(count, (long)maximumPartLength * i);
    }
    var keys = run.Keys;
    var values = run.Values;
    var parts = new IDiskSegment<TKey, TValue>[partCount];
    try
    {
      Parallel.For(0, partCount, i =>
      {
        using var partCreator = new DiskSegmentCreator<TKey, TValue>(Options, IncrementalIdProvider);
        try
        {
          for (var j = bounds[i]; j < bounds[i + 1]; ++j)
            partCreator.Append(keys[j], values[j], IteratorPosition.None);
          parts[i] = partCreator.CreateReadOnlyDiskSegment();
        }
        catch
        {
          partCreator.DropDiskSegment();
          throw;
        }
      });
      for (var i = 0; i < partCount; ++i)
      {
        var first = bounds[i];
        var last = bounds[i + 1] - 1;
        // The creator drops none of the parts it appends, so the run lists them for a failed merge.
        run.WrittenPartIds.Add(parts[i].SegmentId);
        run.WrittenParts.Add(parts[i]);
        multiPartCreator.Append(parts[i], keys[first], keys[last], values[first], values[last]);
      }
    }
    catch
    {
      foreach (var part in parts)
      {
        if (part != null && !run.WrittenPartIds.Contains(part.SegmentId))
          DropIngestPart(part);
      }
      throw;
    }
    run.MoveToEnd();
    return true;
  }

  void DropIngestPart(IDiskSegment<TKey, TValue> part)
  {
    try
    {
      part.Drop();
    }
    catch (Exception e)
    {
      Logger.LogError("Dropping a part of an ingest merge that failed failed. Its files can stay on disk.", e);
    }
  }

  /// <summary>
  /// Drops what a failed ingest merge wrote: the creator's parts and the parts written from the run.
  /// </summary>
  void DropFailedIngestMerge(IDiskSegmentCreator<TKey, TValue> creator, List<IDiskSegment<TKey, TValue>> writtenParts)
  {
    try
    {
      creator.DropDiskSegment();
    }
    catch (Exception e)
    {
      Logger.LogError("Dropping the unfinished disk segment of a failed ingest merge failed. Its files can stay on disk.", e);
      OnCannotDropDiskSegmentCreator?.Invoke(creator, e);
    }
    foreach (var part in writtenParts)
      DropIngestPart(part);
  }

  /// <summary>
  /// Drops the new segment of an ingest merge that no metadata refers to, except the parts of the
  /// old disk segment it reused.
  /// </summary>
  void DropUnattachedIngestMerge(IngestMerge merge)
  {
    var reusedPartIds = new HashSet<long>(merge.AppendedPartIds);
    reusedPartIds.ExceptWith(merge.WrittenPartIds);
    try
    {
      merge.NewDiskSegment.Drop(reusedPartIds);
    }
    catch (Exception e)
    {
      Logger.LogError("Dropping the disk segment of an ingest that did not commit failed. Its files can stay on disk.", e);
      OnCannotDropDiskSegment?.Invoke(merge.NewDiskSegment, e);
    }
  }

  /// <summary>
  /// Makes the merged segment the disk segment, by the rules of a merge of read-only segments: it
  /// becomes the newest bottom segment when it outgrew the disk segment. The meta WAL record is
  /// synced first, and the old disk segment goes except its reused parts. The ingest segment leaves
  /// the reads after the swap, so a reader finds the records in one or the other. Readers and
  /// iterators that hold the old disk segment keep reading it until they let it go, as after a merge.
  /// </summary>
  /// <remarks>
  /// Called under the commit lock, after the commit took its timestamp, so it raises no event: a
  /// handler that committed a transaction here would publish a later timestamp before this commit,
  /// and one that waited for a commit on another thread would wait forever. The release raises them.
  /// </remarks>
  internal void AttachIngestMerge(IngestMerge merge, IngestSegment<TKey, TValue> ingestSegment)
  {
    merge.IsAttaching = true;
    lock (ShortMergerLock)
      PublishMergedDiskSegment(merge.NewDiskSegment, merge.OldDiskSegment, merge.AppendedPartIds);
    merge.IsAttached = true;
    RemoveIngestSegment(ingestSegment);
  }

  /// <summary>
  /// Ends an ingest merge: raises the activation of an attached segment, drops the segment unless the
  /// attach began, and releases the long merger lock. Called on the thread that prepared it, after
  /// the commit released the commit locks.
  /// </summary>
  /// <remarks>
  /// The activation is raised under the long merger lock, as a merge raises it, so the segment is
  /// still the disk segment or the newest bottom segment. The commit ended by then, so a handler that
  /// fails is logged: the caller learns the commit's outcome.
  /// </remarks>
  internal void ReleaseIngestMerge(IngestMerge merge)
  {
    if (!merge.HoldsMergerLock)
      return;
    try
    {
      if (merge.IsAttached)
      {
        try
        {
          OnDiskSegmentActivated?.Invoke(this, merge.NewDiskSegment, false);
        }
        catch (Exception e)
        {
          Logger.LogError("A handler of the activation of an ingested disk segment failed.", e);
        }
      }
      else if (!merge.IsAttaching)
        DropUnattachedIngestMerge(merge);
    }
    finally
    {
      merge.HoldsMergerLock = false;
      LongMergerLock.Exit();
    }
  }
}
