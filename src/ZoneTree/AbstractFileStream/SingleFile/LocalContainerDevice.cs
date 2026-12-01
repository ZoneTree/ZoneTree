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
/// page cache. Elsewhere, a durable write is a write and a sync through <see cref="FileStream.Flush(bool)"/>.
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

  public string Path { get; }

  LocalContainerDevice(string path, SafeFileHandle handle)
  {
    Path = path;
    Handle = handle;
    Stream = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 0);
    CanWriteThrough = OperatingSystem.IsLinux();
    CanDataSync = OperatingSystem.IsLinux();
    CanAllocate = OperatingSystem.IsLinux();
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
      return new LocalContainerDevice(path, handle);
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
    RandomAccess.Write(Handle, buffer, offset);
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

  public void SetLength(long length)
  {
    Stream.SetLength(length);
  }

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

  [DllImport("libc", EntryPoint = "fallocate", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern int FAllocate(SafeFileHandle handle, int mode, long offset, long length);

  [DllImport("libc", EntryPoint = "pwritev2", SetLastError = true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
  static extern nint PWriteV2(SafeFileHandle handle, IoVector* vectors, int count, long offset, int flags);
#pragma warning restore SYSLIB1054
}
