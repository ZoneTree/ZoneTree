using System.Collections.Concurrent;
using ZoneTree.Exceptions;

namespace ZoneTree.WAL;

internal sealed partial class SharedWalStore<TKey, TValue>
{
  // The writer assigns journal sequence numbers in queue order. Commands use
  // segment zero and a separate queue, keeping tasks/delegates off data items.
  readonly record struct WorkItem(long SegmentId, long OpIndex, TKey Key, TValue Value);
  sealed record ControlWork(Action Action, TaskCompletionSource Completion);

  readonly ConcurrentQueue<WorkItem> Queue = new();
  readonly ConcurrentQueue<object> Commands = new();
  readonly ManualResetEventSlim WakeWriter = new();
  volatile bool Running;
  Task Writer;

  internal void Append(long id, in TKey key, in TValue value, long opIndex)
  {
    lock (EnqueueLock)
    {
      ThrowIfUnavailable();
      var sequence = checked(QueuedSequence + 1);
      if (IsAsync)
      {
        Queue.Enqueue(new(id, opIndex, key, value));
        QueuedSequence = sequence;
        if ((sequence & 4095) == 0)
          WakeWriter.Set();
      }
      else
      {
        WriteData(id, sequence, key, value, opIndex);
        QueuedSequence = sequence;
      }
    }
  }

  /// <summary>
  /// Data records serialized before the journal's locks: their bytes, one after another, and where each ends.
  /// Each thread reuses its own.
  /// </summary>
  sealed class DataBatch
  {
    // A batch that grew past this is not kept for the thread's next one.
    internal const int MaxKeptLength = 4 * 1024 * 1024;

    internal byte[] Bytes = new byte[16 * 1024];
    internal int[] Ends = new int[256];
    internal int Count;
    internal int Length;
    internal long MaximumOpIndex;
  }

  [ThreadStatic]
  static DataBatch ThreadBatch;

  /// <summary>
  /// Appends the records of several writes of a segment, as consecutive <see cref="Append"/> calls would, under
  /// one acquisition of the journal's locks and in as few writes as the chunks allow.
  /// </summary>
  /// <remarks>
  /// The keys and values are serialized before the locks, on the calling thread, so concurrent writers serialize
  /// in parallel. Under the locks, only the sequences and checksums are written and the bytes copied. The records
  /// take consecutive sequences and are the records Append writes, so recovery reads them as it reads those: a
  /// crash keeps a prefix of them, like it keeps a prefix of any appends.
  /// </remarks>
  internal void AppendBatch(long id, ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values, ReadOnlySpan<long> opIndexes)
  {
    if (keys.Length != values.Length || keys.Length != opIndexes.Length)
      throw new ArgumentException("The keys, values and operation indexes differ in length.");
    if (keys.Length == 0)
      return;
    if (IsAsync)
    {
      lock (EnqueueLock)
      {
        ThrowIfUnavailable();
        var sequence = QueuedSequence;
        for (var i = 0; i < keys.Length; ++i)
        {
          Queue.Enqueue(new(id, opIndexes[i], keys[i], values[i]));
          if ((++sequence & 4095) == 0)
            WakeWriter.Set();
        }
        QueuedSequence = sequence;
      }
      return;
    }
    var batch = SerializeBatch(id, keys, values, opIndexes);
    try
    {
      lock (EnqueueLock)
      {
        ThrowIfUnavailable();
        var first = checked(QueuedSequence + 1);
        WriteDataBatch(id, first, batch);
        QueuedSequence = first + batch.Count - 1;
      }
    }
    finally
    {
      if (batch.Bytes.Length > DataBatch.MaxKeptLength)
        ThreadBatch = null;
    }
  }

  DataBatch SerializeBatch(long id, ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values, ReadOnlySpan<long> opIndexes)
  {
    var batch = ThreadBatch ??= new DataBatch();
    batch.Count = 0;
    batch.Length = 0;
    batch.MaximumOpIndex = 0;
    if (batch.Ends.Length < keys.Length)
      batch.Ends = new int[Math.Max(keys.Length, batch.Ends.Length * 2)];
    for (var i = 0; i < keys.Length; ++i)
    {
      var maximum = SharedWalRecord.GetMaxDataSize(KeySerializer, ValueSerializer, in keys[i], in values[i]);
      var required = checked(batch.Length + maximum);
      if (batch.Bytes.Length < required)
        Array.Resize(ref batch.Bytes, Math.Max(required, (int)Math.Min(Array.MaxLength, 2L * batch.Bytes.Length)));
      batch.Length += SharedWalRecord.SerializeUnsequencedData(KeySerializer, ValueSerializer,
          in keys[i], in values[i], id, opIndexes[i], batch.Bytes.AsSpan(batch.Length, maximum));
      batch.Ends[i] = batch.Length;
      batch.MaximumOpIndex = Math.Max(batch.MaximumOpIndex, opIndexes[i]);
    }
    batch.Count = keys.Length;
    return batch;
  }

  // Writes the batch's records with sequences from the first, in runs that fit the current chunk.
  void WriteDataBatch(long id, long first, DataBatch batch)
  {
    ThrowIfFailed();
    var bytes = batch.Bytes.AsSpan(0, batch.Length);
    for (var i = 0; i < batch.Count; ++i)
    {
      var start = i == 0 ? 0 : batch.Ends[i - 1];
      SharedWalRecord.SetSequence(bytes[start..batch.Ends[i]], first + i);
    }
    lock (StorageLock)
    {
      var channel = GetChannel(id);
      // A write that passed its handle's check just before a drop retired the segment.
      if (channel.Retired)
        throw new WriteAheadLogClosedException(DirectoryPath);
      // Sequencing above has not changed the journal. Once writing starts,
      // any failure can leave a partial record and is permanent.
      try
      {
        var maximumChunkSize = Options.SharedModeOptions.MaximumChunkSize;
        var next = 0;
        var offset = 0;
        while (next < batch.Count)
        {
          // The chunk takes the first record of the run, as it takes a single record.
          PrepareChunk(batch.Ends[next] - offset);
          var end = next + 1;
          var room = maximumChunkSize - Current.Length;
          while (end < batch.Count && batch.Ends[end] - offset <= room)
            ++end;
          var run = bytes[offset..batch.Ends[end - 1]];
          SharedWalRecord.WriteRecord(Current.Stream, run);
          OnRecordAppended(run.Length, first + end - 1, id);
          channel.ContentSize += run.Length;
          offset = batch.Ends[end - 1];
          next = end;
        }
        channel.HasHistory = true;
        channel.CacheValid = false;
        channel.MaximumOpIndex = Math.Max(channel.MaximumOpIndex, batch.MaximumOpIndex);
      }
      catch (Exception e) { Fail(e); throw; }
    }
  }

  void WriteData(long id, long sequence, in TKey key, in TValue value, long opIndex)
  {
    ThrowIfFailed();
    var record = SharedWalRecord.SerializeData(KeySerializer, ValueSerializer, key, value, sequence, id, opIndex);
    lock (StorageLock)
    {
      var channel = GetChannel(id);
      // A write that passed its handle's check just before a drop retired the segment.
      if (channel.Retired)
        throw new WriteAheadLogClosedException(DirectoryPath);
      // Serialization and validation above have not changed the journal. Once
      // writing starts, any failure can leave a partial record and is permanent.
      try
      {
        channel.ContentSize += AppendRecord(record, sequence, id);
        channel.HasHistory = true;
        channel.CacheValid = false;
        channel.MaximumOpIndex = Math.Max(channel.MaximumOpIndex, opIndex);
      }
      catch (Exception e) { Fail(e); throw; }
    }
  }

  internal Task RequestSync()
  {
    long target;
    lock (EnqueueLock)
    {
      if (IsClosing || IsClosed)
        return FinalSync.Task;
      if (IsAsync)
      {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Commands.Enqueue(completion);
        Queue.Enqueue(default);
        WakeWriter.Set();
        return completion.Task;
      }
      target = QueuedSequence;
    }
    try { SyncCore(target); return Task.CompletedTask; }
    catch (Exception e) { return Task.FromException(e); }
  }

  public void Sync() => RequestSync().GetAwaiter().GetResult();

  void SyncCore(long target)
  {
    ThrowIfFailed();
    if (!SyncGroup.Enter(target))
    {
      ThrowIfFailed();
      return;
    }
    try
    {
      lock (SyncLock)
      {
        Chunk[] chunks;
        long covered;
        lock (StorageLock)
        {
          ThrowIfFailed();
          chunks = Chunks.ToArray();
          covered = WrittenSequence;
          if (covered < target)
            throw new InvalidOperationException("A shared WAL sync overtook its queued writes.");
        }
        // Names go first: each chunk's checkpoint, which its sync below writes, then tells
        // a later open that its name is on disk too. Recovery takes a name without its
        // content, as it takes the content without a sync. Rotation during this sync can
        // create further chunks: they stay unmarked, so the next sync persists their names.
        if (Array.Exists(chunks, chunk => !chunk.NameSynced))
        {
          Files.SyncDirectory(DirectoryPath);
          foreach (var chunk in chunks)
            chunk.NameSynced = true;
        }
        // Chunk rotation never waits here. All preceding chunks are made
        // durable before acknowledging a prefix in a later physical file.
        foreach (var chunk in chunks)
        {
          lock (chunk.StreamLock)
          {
            if (chunk.DurableSeal)
              continue;
            if (chunk.Stream == null)
            {
              if (!chunk.Sealed)
                throw new InvalidOperationException("An active shared WAL chunk lost its stream.");
              // Rotation copied the complete chunk, including its seal, into
              // this main file. Flush it directly; reopening CompressedFileStream
              // would rescan the whole chunk just to perform this disk sync.
              using var file = Files.CreateFileStream(chunk.Path, FileMode.Open,
                  FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
              file.Flush(true);
              chunk.DurableSeal = true;
              continue;
            }
            var wasSealed = chunk.Sealed;
            chunk.Stream.SyncToDisk();
            if (wasSealed)
            {
              chunk.Stream.CloseAfterSync();
              chunk.Stream = null;
              chunk.DurableSeal = true;
            }
          }
          // Check after releasing StreamLock: a rotation that could not acquire
          // it leaves closing to this sync. If the seal comes after this check,
          // rotation can acquire the now-free lock and close the stream itself.
          // A seal appended during fsync still needs a later main-file sync.
          if (chunk.Sealed)
            CloseInactiveChunk(chunk);
        }
        ThrowIfFailed();
        SyncGroup.SyncedCount = covered;
      }
    }
    catch (Exception e)
    {
      Fail(e);
      throw e is WriteAheadLogSyncFailedException ? e : new WriteAheadLogSyncFailedException(DirectoryPath, e);
    }
    finally { SyncGroup.Exit(); }
  }

  void RunControl(Action action)
  {
    Task completion = null;
    lock (EnqueueLock)
    {
      ThrowIfUnavailable();
      if (IsAsync)
      {
        completion = EnqueueControl(action);
      }
      else
        action();
    }
    completion?.GetAwaiter().GetResult();
  }

  Task EnqueueControl(Action action)
  {
    var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Commands.Enqueue(new ControlWork(action, source));
    Queue.Enqueue(default);
    WakeWriter.Set();
    return source.Task;
  }

  void StartWriter()
  {
    if (!IsAsync && !Options.EnableSyncJob)
      return;
    Running = true;
    Writer = Task.Factory.StartNew(WriteLoop, CancellationToken.None,
        TaskCreationOptions.LongRunning, TaskScheduler.Default);
  }

  void StopWriter()
  {
    Running = false;
    WakeWriter.Set();
    Writer?.GetAwaiter().GetResult();
    Writer = null;
    if (IsAsync)
      DrainQueue(false);
  }

  void WriteLoop()
  {
    while (Running)
    {
      if (IsAsync)
        DrainQueue(true);
      else if (HasNewWrites && Volatile.Read(ref WrittenSequence) > SyncGroup.SyncedCount)
        try { SyncCore(Volatile.Read(ref WrittenSequence)); }
        catch { /* The failure is sticky and future explicit syncs report it. */ }
      WakeWriter.Reset();
      // Reset before checking the stop flag and the queue: a stop or a producer racing
      // the wait either is visible here or leaves the wake signal set.
      if (!Running)
        break;
      if (IsAsync && !Queue.IsEmpty)
        continue;
      var interval = IsAsync ? Options.EmptyQueuePollInterval :
          Options.SyncJobInterval;
      if (interval == TimeSpan.Zero) Thread.Yield();
      else WakeWriter.Wait(interval);
    }
  }

  void DrainQueue(bool background)
  {
    List<TaskCompletionSource> requests = null;
    // The requests cover the writes queued before them. The writes drained after
    // them need no sync, so a background sync may already cover the requests.
    long requestedSequence = 0;
    var remaining = -1;
    while (remaining != 0 && Queue.TryDequeue(out var item))
    {
      if (remaining > 0) --remaining;
      if (item.SegmentId != 0)
      {
        if (Failure == null)
          try { WriteData(item.SegmentId, WrittenSequence + 1, item.Key, item.Value, item.OpIndex); }
          catch (Exception e) { Fail(e); }
        continue;
      }
      Commands.TryDequeue(out var command);
      switch (command)
      {
        case ControlWork control:
          try { ThrowIfFailed(); control.Action(); control.Completion.TrySetResult(); }
          catch (Exception e) { Fail(e); control.Completion.TrySetException(e); }
          break;
        case TaskCompletionSource sync:
          if (remaining < 0) remaining = Queue.Count;
          requestedSequence = WrittenSequence;
          (requests ??= new()).Add(sync);
          break;
      }
    }
    if (requests != null || (background && HasNewWrites && WrittenSequence > SyncGroup.SyncedCount && Queue.IsEmpty))
    {
      Exception error = null;
      try { SyncCore(requests != null ? requestedSequence : WrittenSequence); }
      catch (Exception e) { error = e; }
      if (requests != null)
        foreach (var request in requests)
          if (error == null) request.TrySetResult();
          else request.TrySetException(error);
    }
  }
}
