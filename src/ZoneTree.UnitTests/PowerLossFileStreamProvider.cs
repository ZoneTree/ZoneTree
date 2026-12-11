using System.Collections.Concurrent;
using ZoneTree.AbstractFileStream;

namespace ZoneTree.UnitTests;

/// <summary>
/// An in-memory file stream provider that also keeps the content
/// a power loss would leave on the disk.
/// </summary>
/// <remarks>
/// A file keeps the content of its last disk sync (Flush(true)).
/// File creation, deletion and replacement are durable at once,
/// like metadata operations of a journaling file system.
/// </remarks>
public sealed class PowerLossFileStreamProvider : IFileStreamProvider
{
  readonly InMemoryFileStreamProvider Live = new();

  readonly Dictionary<string, byte[]> Durable = new(StringComparer.Ordinal);

  readonly Lock SyncRoot = new();

  int diskSyncCount;

  int directorySyncCount;

  int durableChangeCount;

  int openStreamCount;

  int peakOpenStreamCount;

  public int OpenStreamCount => Volatile.Read(ref openStreamCount);

  public int PeakOpenStreamCount => Volatile.Read(ref peakOpenStreamCount);

  void OnStreamOpened()
  {
    var current = Interlocked.Increment(ref openStreamCount);
    var peak = Volatile.Read(ref peakOpenStreamCount);
    while (current > peak)
    {
      var previous = Interlocked.CompareExchange(ref peakOpenStreamCount, current, peak);
      if (previous == peak) break;
      peak = previous;
    }
  }

  readonly ConcurrentQueue<string> replacedFiles = new();

  /// <summary>
  /// The number of disk syncs.
  /// </summary>
  public int DiskSyncCount => Volatile.Read(ref diskSyncCount);

  /// <summary>
  /// The number of directory syncs.
  /// </summary>
  public int DirectorySyncCount => Volatile.Read(ref directorySyncCount);

  /// <summary>
  /// The number of changes of the durable content: disk syncs, and the creations,
  /// deletions, replacements and moves of files.
  /// </summary>
  public int DurableChangeCount => Volatile.Read(ref durableChangeCount);

  /// <summary>
  /// The destination files of the replacements.
  /// </summary>
  public IReadOnlyCollection<string> ReplacedFiles => replacedFiles;

  /// <summary>
  /// Makes a disk sync of the matching files fail.
  /// </summary>
  public Func<string, bool> FailDiskSync { get; set; }

  /// <summary>
  /// Blocks a disk sync of the matching files until it returns.
  /// </summary>
  public Action<string> BeforeDiskSync { get; set; }

  public Action<string> BeforeDirectorySync { get; set; }

  /// <summary>
  /// Called after a file length change, before any later change of the file.
  /// </summary>
  public Action<string> AfterSetLength { get; set; }

  public Action<string> AfterWrite { get; set; }

  /// <summary>
  /// Called after every change of the durable content.
  /// </summary>
  public Action OnDurableChange { get; set; }

  public PowerLossFileStreamProvider()
  {
  }

  PowerLossFileStreamProvider(Dictionary<string, byte[]> files)
  {
    foreach (var (path, bytes) in files)
    {
      var directory = Path.GetDirectoryName(path);
      if (!string.IsNullOrEmpty(directory))
        Live.CreateDirectory(directory);
      using var stream = Live.CreateFileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
      stream.Write(bytes, 0, bytes.Length);
      Durable[path] = bytes;
    }
  }

  /// <summary>
  /// Creates a provider with the files that a power loss at this moment leaves.
  /// </summary>
  public PowerLossFileStreamProvider SimulatePowerLoss()
  {
    lock (SyncRoot)
    {
      return new PowerLossFileStreamProvider(
          Durable.ToDictionary(x => x.Key, x => x.Value.ToArray(), StringComparer.Ordinal));
    }
  }

  /// <summary>
  /// Creates a provider with the files that a power loss during a disk sync can
  /// leave: each unsynced file keeps its old or new size, and each of its sectors
  /// independently keeps its old or new content. Bytes beyond the old content
  /// read as zeros, like a size extension persisted without its data.
  /// </summary>
  public PowerLossFileStreamProvider SimulateTornPowerLoss(Random random)
  {
    lock (SyncRoot)
    {
      return new PowerLossFileStreamProvider(
          Durable.ToDictionary(
              x => x.Key,
              x => Tear(x.Value, ReadLiveOrDurable(x.Key, x.Value), random),
              StringComparer.Ordinal));
    }
  }

  byte[] ReadLiveOrDurable(string path, byte[] durable)
  {
    // A deletion on another thread can remove the live file before bookkeeping.
    try
    {
      return Live.ReadAllBytes(path);
    }
    catch (FileNotFoundException)
    {
      return durable;
    }
  }

  static byte[] Tear(byte[] durable, byte[] live, Random random)
  {
    const int sectorSize = 512;
    if (durable.AsSpan().SequenceEqual(live))
      return durable.ToArray();
    var torn = new byte[random.Next(2) == 0 ? durable.Length : live.Length];
    for (var start = 0; start < torn.Length; start += sectorSize)
    {
      var source = random.Next(2) == 0 ? durable : live;
      if (start < source.Length)
        source.AsSpan(start, Math.Min(Math.Min(sectorSize, source.Length - start), torn.Length - start))
            .CopyTo(torn.AsSpan(start));
    }
    return torn;
  }

  static string NormalizePath(string path)
  {
    path = path.Replace('\\', '/');
    while (path.Contains("//", StringComparison.Ordinal))
      path = path.Replace("//", "/", StringComparison.Ordinal);
    return path.Length > 1 ? path.TrimEnd('/') : path;
  }

  void ChangeDurable(Action change)
  {
    lock (SyncRoot)
    {
      change();
    }
    Interlocked.Increment(ref durableChangeCount);
    OnDurableChange?.Invoke();
  }

  void SyncToDisk(string path)
  {
    BeforeDiskSync?.Invoke(path);
    if (FailDiskSync?.Invoke(path) == true)
      throw new IOException($"Disk sync of {path} failed.");
    Interlocked.Increment(ref diskSyncCount);
    ChangeDurable(() => Durable[path] = Live.ReadAllBytes(path));
  }

  public IFileStream CreateFileStream(
      string path,
      FileMode mode,
      FileAccess access,
      FileShare share,
      int bufferSize = 4096,
      FileOptions options = FileOptions.None)
  {
    path = NormalizePath(path);
    var stream = Live.CreateFileStream(path, mode, access, share, bufferSize, options);
    lock (SyncRoot)
    {
      if (Durable.TryAdd(path, []))
        Interlocked.Increment(ref durableChangeCount);
    }
    return new PowerLossFileStream(this, path, stream);
  }

  public bool FileExists(string path) => Live.FileExists(path);

  public bool DirectoryExists(string path) => Live.DirectoryExists(path);

  public void CreateDirectory(string path) => Live.CreateDirectory(path);

  // This simulator already persists creation, replacement and deletion at
  // once. It does not simulate delayed filesystem namespace persistence.
  public void SyncDirectory(string path)
  {
    BeforeDirectorySync?.Invoke(NormalizePath(path));
    Interlocked.Increment(ref directorySyncCount);
  }

  public void DeleteFile(string path)
  {
    path = NormalizePath(path);
    Live.DeleteFile(path);
    ChangeDurable(() => Durable.Remove(path));
  }

  public void DeleteDirectory(string path, bool recursive)
  {
    path = NormalizePath(path);
    Live.DeleteDirectory(path, recursive);
    ChangeDurable(() =>
    {
      foreach (var file in Durable.Keys.Where(x => x.StartsWith(path + "/", StringComparison.Ordinal)).ToArray())
        Durable.Remove(file);
    });
  }

  public string ReadAllText(string path) => Live.ReadAllText(path);

  public byte[] ReadAllBytes(string path) => Live.ReadAllBytes(path);

  public void Replace(
      string sourceFileName,
      string destinationFileName,
      string destinationBackupFileName)
  {
    sourceFileName = NormalizePath(sourceFileName);
    destinationFileName = NormalizePath(destinationFileName);
    destinationBackupFileName = destinationBackupFileName == null
        ? null
        : NormalizePath(destinationBackupFileName);
    ChangeDurable(() =>
    {
      // Replacement is atomic in this model. Snapshots must not combine the
      // new live file with the old durable file's length or sectors.
      Live.Replace(sourceFileName, destinationFileName, destinationBackupFileName);
      replacedFiles.Enqueue(destinationFileName);
      if (destinationBackupFileName != null &&
          Durable.TryGetValue(destinationFileName, out var destination))
        Durable[destinationBackupFileName] = destination;
      Durable[destinationFileName] = Durable[sourceFileName];
      Durable.Remove(sourceFileName);
    });
  }

  public DurableFileWriter GetDurableFileWriter() => new(this);

  public IReadOnlyList<string> GetDirectories(string path) => Live.GetDirectories(path);

  public IReadOnlyList<string> GetFiles(string path) => Live.GetFiles(path);

  public void MoveFile(string sourcePath, string destinationPath)
  {
    sourcePath = NormalizePath(sourcePath);
    destinationPath = NormalizePath(destinationPath);
    ChangeDurable(() =>
    {
      Live.MoveFile(sourcePath, destinationPath);
      Durable[destinationPath] = Durable[sourcePath];
      Durable.Remove(sourcePath);
    });
  }

  public string CombinePaths(string path1, string path2) => Live.CombinePaths(path1, path2);

  sealed class PowerLossFileStream : Stream, IFileStream
  {
    readonly PowerLossFileStreamProvider Provider;

    readonly IFileStream Inner;

    readonly Stream InnerStream;

    int IsDisposed;

    public string FilePath { get; }

    public PowerLossFileStream(PowerLossFileStreamProvider provider, string path, IFileStream inner)
    {
      Provider = provider;
      FilePath = path;
      Inner = inner;
      InnerStream = inner.ToStream();
      Provider.OnStreamOpened();
    }

    public override bool CanRead => InnerStream.CanRead;

    public override bool CanSeek => InnerStream.CanSeek;

    public override bool CanWrite => InnerStream.CanWrite;

    public override long Length => InnerStream.Length;

    public override long Position
    {
      get => InnerStream.Position;
      set => InnerStream.Position = value;
    }

    public override void Flush() => InnerStream.Flush();

    public void Flush(bool flushToDisk)
    {
      InnerStream.Flush();
      if (flushToDisk)
        Provider.SyncToDisk(FilePath);
    }

    public override int Read(byte[] buffer, int offset, int count) => InnerStream.Read(buffer, offset, count);

    public override int Read(Span<byte> buffer) => InnerStream.Read(buffer);

    public int ReadFaster(byte[] buffer, int offset, int count) => Inner.ReadFaster(buffer, offset, count);

    public override long Seek(long offset, SeekOrigin origin) => InnerStream.Seek(offset, origin);

    public override void SetLength(long value)
    {
      InnerStream.SetLength(value);
      Provider.AfterSetLength?.Invoke(FilePath);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
      InnerStream.Write(buffer, offset, count);
      Provider.AfterWrite?.Invoke(FilePath);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
      InnerStream.Write(buffer);
      Provider.AfterWrite?.Invoke(FilePath);
    }

    public Stream ToStream() => this;

    protected override void Dispose(bool disposing)
    {
      if (disposing && Interlocked.Exchange(ref IsDisposed, 1) == 0)
      {
        try { Inner.Dispose(); }
        finally { Interlocked.Decrement(ref Provider.openStreamCount); }
      }
      base.Dispose(disposing);
    }
  }
}
