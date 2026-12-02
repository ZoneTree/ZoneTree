using System.ComponentModel;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>
/// A container in a file on the local disk, opened with an exclusive lock.
/// </summary>
/// <remarks>
/// <para>
/// The lock is the one <see cref="FileShare.None"/> takes: a share mode on Windows, and <c>flock</c> on Linux and
/// macOS, so another process that opens the file through .NET, or locks it with <c>flock</c>, fails.
/// </para>
/// <para>
/// On Linux, <see cref="Sync"/> is <c>fdatasync</c>, which skips the inode's time stamps, and
/// <see cref="WriteThrough"/> is <c>pwritev2</c> with <c>RWF_DSYNC</c>: the kernel writes back and waits for that
/// range only, so a small durable write does not wait for megabytes that other files of the container have in the
/// page cache, and <see cref="SyncRange"/> asks the same for bytes written before. Elsewhere, a durable write is a
/// write and a sync through <see cref="FileStream.Flush(bool)"/>.
/// </para>
/// <para>
/// On Linux, reads and writes call <c>pread</c> and <c>pwrite</c> on descriptors of their own: one per thread, from a
/// pool of descriptors that each open the file anew through <c>/proc/self/fd</c>. In a multithreaded process the
/// kernel counts a reference on the open file for every <c>pread</c>, so threads that share one descriptor bounce
/// that counter's cache line, which held eight readers to the speed of four; a local file has a descriptor per stream
/// and does not. The descriptors stay valid until <see cref="Dispose"/>, which no I/O may overlap.
/// </para>
/// </remarks>
internal sealed unsafe class LocalContainerDevice : IContainerDevice
{
  // Linux error numbers.
  const int Interrupted = 4; // EINTR
  const int InvalidArgument = 22; // EINVAL
  const int NotImplemented = 38; // ENOSYS
  const int NotSupported = 95; // EOPNOTSUPP

  const int DataSyncFlag = 2; // RWF_DSYNC

  readonly SafeFileHandle Handle;

  // Truncation, and the sync of platforms without fdatasync, go through a stream over the same handle.
  readonly FileStream Stream;

  volatile bool CanWriteThrough;

  volatile bool CanDataSync;

  volatile bool CanAllocate;

  volatile bool CanSyncRange;

  volatile bool CanPunch;

  const int KeepSize = 1; // FALLOC_FL_KEEP_SIZE

  const int PunchHole = 2; // FALLOC_FL_PUNCH_HOLE

  static readonly long PageSize = Environment.SystemPageSize;

  const int ProtectRead = 1; // PROT_READ

  const int MapShared = 1; // MAP_SHARED

  const int MemorySync = 4; // MS_SYNC

  const int ReadWriteCloseOnExec = 2 | 0x80000; // O_RDWR | O_CLOEXEC

  const int ReadOnlyCloseOnExec = 0x80000; // O_RDONLY | O_CLOEXEC

  // On Linux, the descriptors that reads and writes use: the handle's own and more of the same file, or empty.
  readonly int[] Descriptors = Array.Empty<int>();

  // The pool slot of each thread.
  [ThreadStatic]
  static int Slot;

  static int NextSlot;

  public string Path { get; }

  LocalContainerDevice(string path, SafeFileHandle handle, bool readOnly)
  {
    Path = path;
    Handle = handle;
    Stream = new FileStream(handle, readOnly ? FileAccess.Read : FileAccess.ReadWrite, bufferSize: 0);
    CanWriteThrough = OperatingSystem.IsLinux() && !readOnly;
    CanDataSync = OperatingSystem.IsLinux();
    CanAllocate = OperatingSystem.IsLinux() && !readOnly;
    CanSyncRange = OperatingSystem.IsLinux();
    CanPunch = OperatingSystem.IsLinux() && !readOnly;
    if (OperatingSystem.IsLinux())
      Descriptors = OpenDescriptors((int)handle.DangerousGetHandle(), readOnly ? ReadOnlyCloseOnExec : ReadWriteCloseOnExec);
  }

  /// <summary>
  /// Opens the file again through the descriptor's /proc entry: new open files of the same inode, without the
  /// lock, which stays with the handle. Falls back to the handle's descriptor alone.
  /// </summary>
  static int[] OpenDescriptors(int descriptor, int flags)
  {
    var count = Math.Clamp(Environment.ProcessorCount, 1, 16);
    var descriptors = new List<int> { descriptor };
    try
    {
      var procPath = "/proc/self/fd/" + descriptor.ToString(System.Globalization.CultureInfo.InvariantCulture);
      while (descriptors.Count < count)
      {
        var opened = OpenFile(procPath, flags);
        if (opened < 0)
          break;
        descriptors.Add(opened);
      }
    }
    catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
    {
    }
    return descriptors.ToArray();
  }

  int Descriptor
  {
    get
    {
      var descriptors = Descriptors;
      if (descriptors.Length == 0)
        return -1;
      var slot = Slot;
      if (slot == 0)
        Slot = slot = Interlocked.Increment(ref NextSlot);
      return descriptors[(uint)slot % (uint)descriptors.Length];
    }
  }

  /// <summary>
  /// Opens or creates the file with an exclusive lock.
  /// </summary>
  /// <exception cref="IOException">Another process holds the file open.</exception>
  public static LocalContainerDevice Open(string path, bool createIfMissing)
  {
    var handle = File.OpenHandle(
        path,
        createIfMissing ? FileMode.OpenOrCreate : FileMode.Open,
        FileAccess.ReadWrite,
        FileShare.None,
        FileOptions.None);
    try
    {
      return new LocalContainerDevice(path, handle, readOnly: false);
    }
    catch
    {
      handle.Dispose();
      throw;
    }
  }

  /// <summary>
  /// Opens an existing file for reading, with a shared lock: <c>flock</c>'s shared lock on Linux and macOS, and a
  /// share mode that admits only other readers on Windows.
  /// </summary>
  /// <exception cref="IOException">Another process holds the file open for writing.</exception>
  public static LocalContainerDevice OpenReadOnly(string path)
  {
    var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None);
    try
    {
      return new LocalContainerDevice(path, handle, readOnly: true);
    }
    catch
    {
      handle.Dispose();
      throw;
    }
  }

  public long Length => RandomAccess.GetLength(Handle);

  public bool SupportsWriteThrough => CanWriteThrough;

  public int Read(long offset, Span<byte> buffer)
  {
    var total = 0;
    var descriptor = Descriptor;
    if (descriptor >= 0)
    {
      fixed (byte* start = buffer)
      {
        while (total < buffer.Length)
        {
          var read = PRead(descriptor, start + total, (nuint)(buffer.Length - total), offset + total);
          if (read < 0)
          {
            var error = Marshal.GetLastPInvokeError();
            if (error == Interrupted)
              continue;
            throw new IOException($"Could not read '{Path}'.", new Win32Exception(error));
          }
          if (read == 0)
            break;
          total += (int)read;
        }
      }
      return total;
    }
    while (total < buffer.Length)
    {
      var read = RandomAccess.Read(Handle, buffer[total..], offset + total);
      if (read == 0)
        break;
      total += read;
    }
    return total;
  }

  public void Write(long offset, ReadOnlySpan<byte> buffer)
  {
    var descriptor = Descriptor;
    if (descriptor < 0)
    {
      RandomAccess.Write(Handle, buffer, offset);
      return;
    }
    fixed (byte* start = buffer)
    {
      var done = 0;
      while (done < buffer.Length)
      {
        var written = PWrite(descriptor, start + done, (nuint)(buffer.Length - done), offset + done);
        if (written < 0)
        {
          var error = Marshal.GetLastPInvokeError();
          if (error == Interrupted)
            continue;
          throw new IOException($"Could not write to '{Path}'.", new Win32Exception(error));
        }
        done += (int)written;
      }
    }
  }

  public void WriteThrough(long offset, ReadOnlySpan<byte> buffer)
  {
    if (CanWriteThrough && TryWriteDataSync(offset, buffer))
      return;
    Write(offset, buffer);
    Sync();
  }

  /// <summary>
  /// Writes with <c>RWF_DSYNC</c>. Returns false, and turns the path off for good, when the system lacks it.
  /// </summary>
  bool TryWriteDataSync(long offset, ReadOnlySpan<byte> buffer)
  {
    fixed (byte* start = buffer)
    {
      var done = 0;
      while (done < buffer.Length)
      {
        var vector = new IoVector { Base = start + done, Length = (nuint)(buffer.Length - done) };
        nint written;
        try
        {
          written = PWriteV2(Handle, &vector, 1, offset + done, DataSyncFlag);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
          CanWriteThrough = false;
          return false;
        }
        if (written < 0)
        {
          var error = Marshal.GetLastPInvokeError();
          if (error == Interrupted)
            continue;
          // Nothing was written: the kernel or the C library predates RWF_DSYNC, or the file system rejects it.
          if (done == 0 && error is NotImplemented or NotSupported or InvalidArgument)
          {
            CanWriteThrough = false;
            return false;
          }
          throw new IOException($"Could not write to '{Path}'.", new Win32Exception(error));
        }
        done += (int)written;
      }
      return true;
    }
  }

  public void Sync()
  {
    if (CanDataSync)
    {
      try
      {
        while (FDataSync(Handle) != 0)
        {
          var error = Marshal.GetLastPInvokeError();
          if (error != Interrupted)
            throw new IOException($"Could not sync '{Path}'.", new Win32Exception(error));
        }
        return;
      }
      catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
      {
        CanDataSync = false;
      }
    }
    Stream.Flush(true);
  }

  public bool SupportsRangeSync => CanSyncRange;

  int rangeSyncCount;

  /// <summary>The range syncs that synced the range alone.</summary>
  internal int RangeSyncCount => Volatile.Read(ref rangeSyncCount);

  /// <summary>
  /// On Linux, <c>msync</c> with <c>MS_SYNC</c> over a mapping of the range made for the call: the kernel answers
  /// it with <c>vfs_fsync_range</c> over that range, which writes back and waits for the range's dirty pages,
  /// commits what reading them needs, and flushes the device's cache, as <c>fdatasync</c> does for a whole file. A
  /// mapping is the only way to ask for that without writing the bytes, which the call never touches; it works the
  /// same for bytes stored through another mapping of the file. Elsewhere, and if the mapping fails, a whole sync.
  /// </summary>
  public void SyncRange(long offset, long length)
  {
    if (length <= 0)
      return;
    if (CanSyncRange)
    {
      var start = offset / PageSize * PageSize;
      var size = (nuint)(offset + length - start);
      try
      {
        var address = MapMemory(IntPtr.Zero, size, ProtectRead, MapShared, (int)Handle.DangerousGetHandle(), start);
        if (address != new IntPtr(-1))
        {
          try
          {
            if (SyncMemory(address, size, MemorySync) == 0)
            {
              Interlocked.Increment(ref rangeSyncCount);
              return;
            }
            throw new IOException($"Could not sync '{Path}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
          }
          finally
          {
            _ = UnmapMemory(address, size);
          }
        }
        // Out of address space, or a file system that cannot map: this sync covers the whole file.
      }
      catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
      {
        CanSyncRange = false;
      }
    }
    Sync();
  }

  public void SetLength(long length)
  {
    Stream.SetLength(length);
  }

  public bool CanResizeWhileMapped => !OperatingSystem.IsWindows();

  /// <summary>
  /// <c>fallocate</c> on Linux. The new blocks are unwritten extents: the first write converts them after its data is
  /// on the disk, which needs no ordering against other data, unlike a write that allocates.
  /// </summary>
  public void Reserve(long length)
  {
    if (!CanAllocate)
      return;
    var current = Length;
    if (length <= current)
      return;
    try
    {
      while (FAllocate(Handle, 0, current, length - current) != 0)
      {
        var error = Marshal.GetLastPInvokeError();
        if (error == Interrupted)
          continue;
        // The file system cannot preallocate, or the disk is full: writes allocate as they go, and fail when full.
        CanAllocate = error != NotSupported && error != NotImplemented;
        return;
      }
    }
    catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
    {
      CanAllocate = false;
    }
  }

  public bool SupportsPunch => CanPunch;

  /// <summary><c>fallocate</c> with <c>FALLOC_FL_PUNCH_HOLE</c> on Linux; nothing elsewhere.</summary>
  public void Punch(long offset, long length)
  {
    if (!CanPunch || length <= 0)
      return;
    try
    {
      while (FAllocate(Handle, PunchHole | KeepSize, offset, length) != 0)
      {
        var error = Marshal.GetLastPInvokeError();
        if (error == Interrupted)
          continue;
        if (error is NotSupported or NotImplemented)
          CanPunch = false;
        return;
      }
    }
    catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
    {
      CanPunch = false;
    }
  }

  /// <summary><c>fallocate</c> with <c>FALLOC_FL_KEEP_SIZE</c> on Linux; nothing elsewhere.</summary>
  public void Preallocate(long offset, long length)
  {
    if (!CanAllocate || length <= 0)
      return;
    try
    {
      while (FAllocate(Handle, KeepSize, offset, length) != 0)
      {
        var error = Marshal.GetLastPInvokeError();
        if (error == Interrupted)
          continue;
        // A full disk fails the write that needs the space, by itself.
        if (error is NotSupported or NotImplemented)
          CanAllocate = false;
        return;
      }
    }
    catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
    {
      CanAllocate = false;
    }
  }

  public FileMapping Map(long offset, int length, Action release)
  {
    var file = MemoryMappedFile.CreateFromFile(
        Stream, null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
    try
    {
      return new FileMapping(file, file.CreateViewAccessor(offset, length, MemoryMappedFileAccess.ReadWrite), release);
    }
    catch
    {
      file.Dispose();
      throw;
    }
  }

  public void Dispose()
  {
    // The first descriptor is the handle's own, which the handle closes.
    for (var i = 1; i < Descriptors.Length; ++i)
      _ = CloseFile(Descriptors[i]);
    Stream.Dispose();
    Handle.Dispose();
  }

  [StructLayout(LayoutKind.Sequential)]
  struct IoVector
  {
    public byte* Base;
    public nuint Length;
  }

#pragma warning disable SYSLIB1054 // DllImport also supports the .NET 6 target.
  [DllImport("libc", EntryPoint = "fdatasync", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern int FDataSync(SafeFileHandle handle);

#pragma warning disable CA2101 // POSIX paths are UTF-8; LPUTF8Str explicitly supplies that encoding.
  [DllImport("libc", EntryPoint = "open", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern int OpenFile([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
#pragma warning restore CA2101

  [DllImport("libc", EntryPoint = "close", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern int CloseFile(int descriptor);

  [DllImport("libc", EntryPoint = "pread64", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern nint PRead(int descriptor, byte* buffer, nuint count, long offset);

  [DllImport("libc", EntryPoint = "pwrite64", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern nint PWrite(int descriptor, byte* buffer, nuint count, long offset);

  [DllImport("libc", EntryPoint = "fallocate64", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern int FAllocate(SafeFileHandle handle, int mode, long offset, long length);

  [DllImport("libc", EntryPoint = "mmap64", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern IntPtr MapMemory(IntPtr address, nuint length, int protection, int flags, int descriptor, long offset);

  [DllImport("libc", EntryPoint = "msync", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern int SyncMemory(IntPtr address, nuint length, int flags);

  [DllImport("libc", EntryPoint = "munmap", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern int UnmapMemory(IntPtr address, nuint length);

  [DllImport("libc", EntryPoint = "pwritev64v2", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern nint PWriteV2(SafeFileHandle handle, IoVector* vectors, int count, long offset, int flags);
#pragma warning restore SYSLIB1054
}
