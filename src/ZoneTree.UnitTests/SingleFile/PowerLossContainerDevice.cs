using ZoneTree.AbstractFileStream.SingleFile;

namespace ZoneTree.UnitTests.SingleFile;

/// <summary>
/// An in-memory container device that also keeps what a power loss would leave on the disk.
/// </summary>
/// <remarks>
/// <para>
/// A write reaches the "operating system" at once: a crash of the process keeps it. It reaches the "disk" when a
/// sync covers it: <see cref="Sync"/> covers every write, <see cref="WriteThrough"/> its own sectors. A power loss
/// before that may keep each 512-byte sector of it or not, and the file's old or new length.
/// </para>
/// <para>
/// Hooks run before and after each durable change, and after each write, outside the device's lock, so a test can
/// capture the images a power loss or a crash would leave during and after every sync, and start I/O on other
/// threads meanwhile.
/// </para>
/// </remarks>
internal sealed class PowerLossContainerDevice : IContainerDevice
{
  public const int SectorSize = 512;

  readonly object SyncRoot = new();

  byte[] live = new byte[64 * 1024];

  long liveLength;

  byte[] durable = new byte[64 * 1024];

  long durableLength;

  readonly SortedSet<long> dirtySectors = new();

  bool disposed;

  public string Path { get; } = "memory.ztdb";

  public bool SupportsWriteThrough { get; set; } = true;

  public int SyncCount { get; private set; }

  public int WriteThroughCount { get; private set; }

  public bool SupportsRangeSync { get; set; } = true;

  public int RangeSyncCount { get; private set; }

  public int WriteCount { get; private set; }

  /// <summary>Runs before a sync or a durable write changes the durable content.</summary>
  public Action<PowerLossContainerDevice> BeforeDurableChange { get; set; }

  /// <summary>Runs after a sync or a durable write changed the durable content.</summary>
  public Action<PowerLossContainerDevice> AfterDurableChange { get; set; }

  /// <summary>Runs after every write.</summary>
  public Action<PowerLossContainerDevice> AfterWrite { get; set; }

  /// <summary>Makes the next syncs and durable writes fail while it returns true.</summary>
  public Func<bool> FailSync { get; set; }

  public long Length
  {
    get
    {
      lock (SyncRoot)
        return liveLength;
    }
  }

  public long DurableLength
  {
    get
    {
      lock (SyncRoot)
        return durableLength;
    }
  }

  public bool IsDisposed
  {
    get
    {
      lock (SyncRoot)
        return disposed;
    }
  }

  static void Ensure(ref byte[] array, long length)
  {
    if (length <= array.Length)
      return;
    var size = array.Length;
    while (size < length)
      size *= 2;
    Array.Resize(ref array, size);
  }

  public int Read(long offset, Span<byte> buffer)
  {
    lock (SyncRoot)
    {
      ThrowIfDisposed();
      if (offset >= liveLength)
        return 0;
      var count = (int)Math.Min(buffer.Length, liveLength - offset);
      live.AsSpan((int)offset, count).CopyTo(buffer);
      return count;
    }
  }

  public void Write(long offset, ReadOnlySpan<byte> buffer)
  {
    lock (SyncRoot)
    {
      ThrowIfDisposed();
      WriteLive(offset, buffer);
      ++WriteCount;
    }
    // Outside the lock, as the durable hooks: a hook that takes a lock of the test before the device's lock would
    // otherwise deadlock with a hook on another thread.
    AfterWrite?.Invoke(this);
  }

  void WriteLive(long offset, ReadOnlySpan<byte> buffer)
  {
    var end = offset + buffer.Length;
    Ensure(ref live, end);
    if (offset > liveLength)
      live.AsSpan((int)liveLength, (int)(offset - liveLength)).Clear();
    buffer.CopyTo(live.AsSpan((int)offset));
    if (end > liveLength)
      liveLength = end;
    for (var sector = offset / SectorSize; sector * SectorSize < end; ++sector)
      dirtySectors.Add(sector);
  }

  public void WriteThrough(long offset, ReadOnlySpan<byte> buffer)
  {
    lock (SyncRoot)
    {
      ThrowIfDisposed();
      WriteLive(offset, buffer);
      ++WriteCount;
    }
    // The hooks run outside the lock, so that I/O they start on other threads can proceed, as on a real device.
    BeforeDurableChange?.Invoke(this);
    lock (SyncRoot)
    {
      if (FailSync?.Invoke() == true)
        throw new IOException("Simulated durable write failure.");
      var end = offset + buffer.Length;
      for (var sector = offset / SectorSize; sector * SectorSize < end; ++sector)
        PersistSector(sector);
      if (end > durableLength)
        durableLength = end;
      ++WriteThroughCount;
    }
    AfterDurableChange?.Invoke(this);
  }

  void PersistSector(long sector)
  {
    if (!dirtySectors.Remove(sector))
      return;
    var start = sector * SectorSize;
    Ensure(ref durable, start + SectorSize);
    var count = (int)Math.Max(0, Math.Min(SectorSize, liveLength - start));
    if (count > 0)
      live.AsSpan((int)start, count).CopyTo(durable.AsSpan((int)start));
    durable.AsSpan((int)start + count, SectorSize - count).Clear();
  }

  public void Sync()
  {
    lock (SyncRoot)
      ThrowIfDisposed();
    BeforeDurableChange?.Invoke(this);
    lock (SyncRoot)
    {
      if (FailSync?.Invoke() == true)
        throw new IOException("Simulated sync failure.");
      // A real sync covers at least the writes completed before it began; this one covers every write so far.
      foreach (var sector in dirtySectors.ToArray())
        PersistSector(sector);
      if (liveLength < durableLength)
      {
        Ensure(ref durable, durableLength);
        durable.AsSpan((int)liveLength, (int)(durableLength - liveLength)).Clear();
      }
      durableLength = liveLength;
      ++SyncCount;
    }
    AfterDurableChange?.Invoke(this);
  }

  public void SyncRange(long offset, long length)
  {
    if (!SupportsRangeSync)
    {
      Sync();
      return;
    }
    lock (SyncRoot)
      ThrowIfDisposed();
    BeforeDurableChange?.Invoke(this);
    lock (SyncRoot)
    {
      if (FailSync?.Invoke() == true)
        throw new IOException("Simulated range sync failure.");
      // The sectors of the range and the length up to its end, no more: a real range sync may make more durable.
      var end = Math.Min(offset + length, liveLength);
      for (var sector = offset / SectorSize; sector * SectorSize < end; ++sector)
        PersistSector(sector);
      if (end > durableLength)
        durableLength = end;
      ++RangeSyncCount;
    }
    AfterDurableChange?.Invoke(this);
  }

  public bool SupportsPunch { get; set; } = true;

  // It maps nothing, so a resize never meets a mapping.
  public bool CanResizeWhileMapped => true;

  public int PunchCount { get; private set; }

  public int PreallocateCount { get; private set; }

  /// <summary>
  /// A punched range reads as zeros at once and after any power loss: the harshest outcome, which exposes a punch
  /// of blocks that a durable record still refers to.
  /// </summary>
  public void Punch(long offset, long length)
  {
    lock (SyncRoot)
    {
      ThrowIfDisposed();
      var end = Math.Min(offset + length, liveLength);
      if (end > offset)
        live.AsSpan((int)offset, (int)(end - offset)).Clear();
      var durableEnd = Math.Min(offset + length, durableLength);
      if (durableEnd > offset)
        durable.AsSpan((int)offset, (int)(durableEnd - offset)).Clear();
      ++PunchCount;
    }
  }

  public void Preallocate(long offset, long length)
  {
    lock (SyncRoot)
    {
      ThrowIfDisposed();
      ++PreallocateCount;
    }
  }

  public void SetLength(long length)
  {
    lock (SyncRoot)
    {
      ThrowIfDisposed();
      Ensure(ref live, length);
      if (length > liveLength)
        live.AsSpan((int)liveLength, (int)(length - liveLength)).Clear();
      else
        live.AsSpan((int)length, (int)(liveLength - length)).Clear();
      // The sectors that change are those between the two lengths.
      var from = Math.Min(length, liveLength);
      var to = Math.Max(length, liveLength);
      for (var sector = from / SectorSize; sector * SectorSize < to; ++sector)
        dirtySectors.Add(sector);
      liveLength = length;
    }
  }

  public int ReserveCount { get; private set; }

  /// <summary>Like <c>fallocate</c>: extends the file with zeros, which a sync makes durable.</summary>
  public void Reserve(long length)
  {
    lock (SyncRoot)
    {
      ++ReserveCount;
      if (length > liveLength)
        SetLength(length);
    }
  }

  /// <summary>An array cannot be mapped: the provider writes through it instead.</summary>
  public ZoneTree.AbstractFileStream.FileMapping Map(long offset, int length, Action release) => null;

  public void Dispose()
  {
    lock (SyncRoot)
      disposed = true;
  }

  void ThrowIfDisposed()
  {
    if (disposed)
      throw new ObjectDisposedException(nameof(PowerLossContainerDevice));
  }

  PowerLossContainerDevice CopyWith(byte[] content, long length)
  {
    var copy = new PowerLossContainerDevice { SupportsWriteThrough = SupportsWriteThrough };
    Ensure(ref copy.live, length);
    Ensure(ref copy.durable, length);
    content.AsSpan(0, (int)length).CopyTo(copy.live);
    content.AsSpan(0, (int)length).CopyTo(copy.durable);
    copy.liveLength = length;
    copy.durableLength = length;
    return copy;
  }

  /// <summary>The image a power loss leaves now when no unsynced write reached the disk.</summary>
  public PowerLossContainerDevice SimulatePowerLoss()
  {
    lock (SyncRoot)
      return CopyWith(durable, durableLength);
  }

  /// <summary>
  /// An image a power loss can leave now: each unsynced sector keeps its old or its new content, and the file its
  /// old or its new length. Bytes the disk never held read as zeros.
  /// </summary>
  public PowerLossContainerDevice SimulateTornPowerLoss(Random random)
  {
    lock (SyncRoot)
    {
      var length = random.Next(2) == 0 ? durableLength : liveLength;
      var size = Math.Max(Math.Max(length, liveLength), durableLength);
      var content = new byte[Math.Max(size, 1)];
      durable.AsSpan(0, (int)Math.Min(durable.Length, size)).CopyTo(content);
      foreach (var sector in dirtySectors)
      {
        if (random.Next(2) == 0)
          continue;
        var start = sector * SectorSize;
        if (start >= size)
          continue;
        var count = (int)Math.Min(SectorSize, size - start);
        var liveCount = (int)Math.Max(0, Math.Min(count, liveLength - start));
        if (liveCount > 0)
          live.AsSpan((int)start, liveCount).CopyTo(content.AsSpan((int)start));
        content.AsSpan((int)start + liveCount, count - liveCount).Clear();
      }
      return CopyWith(content, length);
    }
  }

  /// <summary>The image a crash of the process leaves: every write, synced or not.</summary>
  public PowerLossContainerDevice SimulateProcessCrash()
  {
    lock (SyncRoot)
    {
      var copy = CopyWith(live, liveLength);
      // Unsynced writes stay unsynced, so a later power loss can still lose them.
      Ensure(ref copy.durable, Math.Max(durableLength, 1));
      Array.Clear(copy.durable);
      durable.AsSpan(0, (int)Math.Min(durable.Length, copy.durable.Length)).CopyTo(copy.durable);
      copy.durableLength = durableLength;
      foreach (var sector in dirtySectors)
        copy.dirtySectors.Add(sector);
      return copy;
    }
  }

  /// <summary>Changes bytes in place, in both the live and the durable content, to simulate damage.</summary>
  public void Damage(long offset, int count, byte xor = 0x5A)
  {
    lock (SyncRoot)
    {
      for (var i = 0; i < count; ++i)
      {
        live[offset + i] ^= xor;
        durable[offset + i] ^= xor;
      }
    }
  }

  public byte[] ReadDurable(long offset, int count)
  {
    lock (SyncRoot)
      return durable.AsSpan((int)offset, count).ToArray();
  }
}
