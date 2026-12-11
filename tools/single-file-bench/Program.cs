using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using ZoneTree.AbstractFileStream;
using ZoneTree.AbstractFileStream.SingleFile;

// Compares LocalFileStreamProvider (a directory of files) with SingleFileStreamProvider (one container file) on
// the file access patterns of ZoneTree. Not part of the solution or CI.
//
//   dotnet run -c Release -- DATA_DIRECTORY [rounds] [scenarios, comma separated]
//
// Each round runs every scenario on both providers, alternating which goes first, and the report shows the median
// of the rounds. The data directory must be on the disk under test (not tmpfs); everything in it is deleted.

var root = args.Length > 0 ? args[0] : throw new ArgumentException("Give a data directory.");
if (args.Length > 1 && args[1] == "readprobe")
{
  ReadProbe.Run(root);
  return;
}
if (args.Length > 1 && args[1] == "open")
{
  // open DATA_DIRECTORY open JOURNAL_SIZE: the time to open a container with a few files and read one.
  OpenCost(long.Parse(args[2]));
  return;
}
var rounds = args.Length > 1 ? int.Parse(args[1]) : 3;
var only = args.Length > 2 ? args[2].Split(',').ToHashSet() : null;

var scenarios = new (string Name, Func<IFileStreamProvider, (string Metric, double Value)[]> Run)[]
{
  ("wal", provider => Wal(provider, 2000, 1024)),
  ("seq-write", provider => [("seq-write MB/s", SequentialWrite(provider, 1L << 30))]),
  ("read-4m", provider => [("read-4m MB/s", RandomReads(provider, 4 << 20, 256, 1))]),
  ("read-4k", provider => [("read-4k kreads/s, 8 threads", RandomReads(provider, 4096, 400_000, 8) / 1000)]),
  ("writers", provider => [("writers MB/s, 8 threads", ConcurrentWriters(provider, 8, 128L << 20))]),
  ("churn", provider => [("churn ops/s", Churn(provider, 1000))]),
  ("wal-under-load", provider => WalUnderLoad(provider, 2L << 30)),
  ("mapped-wal", provider => MappedWal(provider, 2000)),
  ("mapped-wal-under-load", provider => MappedWalUnderLoad(provider, 2L << 30)),
  ("space", Space),
};

var results = new Dictionary<(string Metric, string Kind), List<double>>();
var metrics = new List<string>();
// A short warm-up of every code path, not reported.
foreach (var kind in new[] { "local", "single" })
  Measure(kind, provider => Wal(provider, 50, 1024));

for (var round = 0; round < rounds; ++round)
{
  foreach (var (name, run) in scenarios)
  {
    if (only != null && !only.Contains(name))
      continue;
    var kinds = round % 2 == 0 ? new[] { "local", "single" } : new[] { "single", "local" };
    foreach (var kind in kinds)
    {
      foreach (var (metric, value) in Measure(kind, run))
      {
        if (!results.TryGetValue((metric, kind), out var list))
        {
          results[(metric, kind)] = list = new List<double>();
          if (!metrics.Contains(metric))
            metrics.Add(metric);
        }
        list.Add(value);
        Console.Error.WriteLine($"round {round} {metric} {kind}: {value:N1}");
      }
    }
  }
}

Console.WriteLine($"{"metric (median of " + rounds + ")",-34}{"directory",14}{"single file",14}{"single/dir",12}");
foreach (var metric in metrics)
{
  var local = Median(results[(metric, "local")]);
  var single = Median(results[(metric, "single")]);
  Console.WriteLine($"{metric,-34}{local,14:N1}{single,14:N1}{single / local,11:N2}x");
}

(string Metric, double Value)[] Measure(string kind, Func<IFileStreamProvider, (string Metric, double Value)[]> run)
{
  if (Directory.Exists(root))
    Directory.Delete(root, true);
  Directory.CreateDirectory(root);
  try
  {
    if (kind == "local")
      return run(new LocalFileStreamProvider());
    // SINGLEFILE_PUNCH sets the punch threshold in bytes, 0 for none.
    var options = new SingleFileOptions();
    if (long.TryParse(Environment.GetEnvironmentVariable("SINGLEFILE_PUNCH"), out var punch))
      options.PunchThreshold = punch;
    using var container = SingleFileStreamProvider.Open(Path.Combine(root, "container.ztdb"), options);
    return run(container);
  }
  finally
  {
    Directory.Delete(root, true);
  }
}

static double Median(List<double> values)
{
  var sorted = values.OrderBy(x => x).ToList();
  return sorted[sorted.Count / 2];
}

string PathOf(string name) => Path.Combine(root, name);

IFileStream Create(IFileStreamProvider provider, string name, int bufferSize = 4096)
    => provider.CreateFileStream(PathOf(name), FileMode.Create, FileAccess.ReadWrite, FileShare.Read, bufferSize);

// The WAL: small appends, each made durable before the next, as a commit under synchronous=FULL.
(string, double)[] Wal(IFileStreamProvider provider, int commits, int size)
{
  var record = new byte[size];
  var times = new List<double>(commits);
  using var stream = Create(provider, "wal", size * 4);
  var sw = Stopwatch.StartNew();
  for (var i = 0; i < commits; ++i)
  {
    var start = Stopwatch.GetTimestamp();
    record[0] = (byte)i;
    stream.Write(record);
    stream.Flush(true);
    times.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
  }
  var rate = commits / sw.Elapsed.TotalSeconds;
  times.Sort();
  return [("wal commits/s", rate), ("wal p50 us", times[times.Count / 2]), ("wal p99 us", times[(int)(times.Count * 0.99)])];
}

// ZoneTree's WAL tail under synchronous=FULL: a record stored into a mapping of the tail file, then the mapping's
// flush and Flush(true), as CompressedFileStream does. The mapping API is internal to ZoneTree.
static (MemoryMappedViewAccessor View, Action Release) MapTail(IFileStream stream, int length)
{
  const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
  var mappable = typeof(IFileStream).Assembly.GetType("ZoneTree.AbstractFileStream.IMappableFileStream", true)!;
  var mapping = mappable.GetMethod("MapPrefix")!.Invoke(stream, [length])
      ?? throw new InvalidOperationException("The stream did not map its prefix.");
  var type = mapping.GetType();
  var view = (MemoryMappedViewAccessor)type.GetProperty("View", All)!.GetValue(mapping)!;
  var file = (MemoryMappedFile)type.GetProperty("File", All)!.GetValue(mapping)!;
  var released = type.GetMethod("Released", All)!;
  return (view, () =>
  {
    view.Dispose();
    file.Dispose();
    released.Invoke(mapping, null);
  });
}

const int TailSize = 64 << 10;

(string, double)[] MappedCommits(IFileStreamProvider provider, Func<bool> more, string prefix)
{
  var record = new byte[1024];
  var times = new List<double>();
  using var stream = Create(provider, "wal", 0);
  stream.Write(new byte[TailSize]);
  stream.Flush(true);
  var (view, release) = MapTail(stream, TailSize);
  try
  {
    var position = 0;
    var sw = Stopwatch.StartNew();
    while (more())
    {
      var start = Stopwatch.GetTimestamp();
      record[0] = (byte)times.Count;
      view.WriteArray(position, record, 0, record.Length);
      position = (position + record.Length) % TailSize;
      view.Flush();
      stream.Flush(true);
      times.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
    }
    var rate = times.Count / sw.Elapsed.TotalSeconds;
    times.Sort();
    return [
      (prefix + " commits/s", rate),
      (prefix + " p50 us", times.Count == 0 ? 0 : times[times.Count / 2]),
      (prefix + " p99 us", times.Count == 0 ? 0 : times[(int)(times.Count * 0.99)]),
    ];
  }
  finally
  {
    release();
  }
}

(string, double)[] MappedWal(IFileStreamProvider provider, int commits)
{
  var count = 0;
  return MappedCommits(provider, () => count++ < commits, "mapped wal");
}

(string, double)[] MappedWalUnderLoad(IFileStreamProvider provider, long mergeSize)
{
  var done = 0;
  var mergeTime = Stopwatch.StartNew();
  var merge = Task.Run(() =>
  {
    var chunk = new byte[1 << 20];
    new Random(3).NextBytes(chunk);
    using var stream = Create(provider, "merge");
    for (long written = 0; written < mergeSize; written += chunk.Length)
    {
      stream.Write(chunk);
      stream.Flush(false);
    }
    stream.Flush(true);
    Volatile.Write(ref done, 1);
  });
  var result = MappedCommits(provider, () => Volatile.Read(ref done) == 0, "loaded mapped wal");
  merge.Wait();
  return [.. result, ("loaded mapped merge MB/s", mergeSize / 1e6 / mergeTime.Elapsed.TotalSeconds)];
}

// Disk space: 64 segment files of 16 MiB, every other one deleted, then 32 new ones written into the freed space.
(string, double)[] Space(IFileStreamProvider provider)
{
  var chunk = new byte[1 << 20];
  new Random(5).NextBytes(chunk);
  void Write(string name)
  {
    using var stream = Create(provider, name);
    for (var i = 0; i < 16; ++i)
      stream.Write(chunk);
    stream.Flush(true);
  }
  for (var i = 0; i < 64; ++i)
    Write($"segment{i}");
  for (var i = 0; i < 64; i += 2)
    provider.DeleteFile(PathOf($"segment{i}"));
  provider.SyncDirectory(root);
  var deleted = Allocated(root);
  var sw = Stopwatch.StartNew();
  for (var i = 0; i < 32; ++i)
    Write($"new{i}");
  var reuse = 512 / sw.Elapsed.TotalSeconds;
  var reused = Allocated(root);
  return [
    ("space MiB on disk, 512 live", deleted / 1048576.0),
    ("space reuse MB/s", reuse),
    ("space MiB on disk, 1024 live", reused / 1048576.0),
  ];
}

// The disk space a directory's files use: du's allocated bytes.
static long Allocated(string directory)
{
  var info = new ProcessStartInfo("du", ["-sB1", directory]) { RedirectStandardOutput = true };
  using var du = Process.Start(info)!;
  var output = du.StandardOutput.ReadToEnd();
  du.WaitForExit();
  return long.Parse(output.Split('\t')[0], System.Globalization.CultureInfo.InvariantCulture);
}

// A disk segment: large appends through a 4 KiB stream buffer, flushed to the OS per 4 MiB block, synced at the end.
double SequentialWrite(IFileStreamProvider provider, long total)
{
  var chunk = new byte[1 << 20];
  new Random(1).NextBytes(chunk);
  var sw = Stopwatch.StartNew();
  using (var stream = Create(provider, "segment"))
  {
    for (long written = 0; written < total; written += chunk.Length)
    {
      stream.Write(chunk);
      if ((written + chunk.Length) % (4 << 20) == 0)
        stream.Flush(false);
    }
    stream.Flush(true);
  }
  return total / 1e6 / sw.Elapsed.TotalSeconds;
}

void Prepare(IFileStreamProvider provider, string name, long size)
{
  var chunk = new byte[1 << 20];
  new Random(2).NextBytes(chunk);
  using var stream = Create(provider, name);
  for (long written = 0; written < size; written += chunk.Length)
    stream.Write(chunk);
  stream.Flush(true);
}

// Random reads of one size from a 1 GiB file, on several threads with a stream each, as disk segment reads are.
double RandomReads(IFileStreamProvider provider, int size, int count, int threads)
{
  const long fileSize = 1L << 30;
  Prepare(provider, "data", fileSize);
  var sw = Stopwatch.StartNew();
  Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, thread =>
  {
    var buffer = new byte[size];
    var random = new Random(thread);
    using var stream = provider.CreateFileStream(PathOf("data"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096);
    for (var i = 0; i < count / threads; ++i)
    {
      stream.Position = random.NextInt64(fileSize / size) * size;
      stream.ReadFaster(buffer, 0, size);
    }
  });
  var seconds = sw.Elapsed.TotalSeconds;
  return size >= 1 << 20 ? (long)count * size / 1e6 / seconds : count / seconds;
}

// Merges and parallel part writers: several files written at once, each synced at its end.
double ConcurrentWriters(IFileStreamProvider provider, int writers, long each)
{
  var sw = Stopwatch.StartNew();
  Parallel.For(0, writers, new ParallelOptions { MaxDegreeOfParallelism = writers }, writer =>
  {
    var chunk = new byte[1 << 20];
    new Random(writer).NextBytes(chunk);
    using var stream = Create(provider, $"part{writer}");
    for (long written = 0; written < each; written += chunk.Length)
      stream.Write(chunk);
    stream.Flush(true);
  });
  return writers * each / 1e6 / sw.Elapsed.TotalSeconds;
}

// Metadata saves: a small file written durably and renamed over the old one, then the directory synced.
double Churn(IFileStreamProvider provider, int count)
{
  var writer = provider.GetDurableFileWriter();
  var bytes = new byte[1024];
  provider.CreateDirectory(PathOf("meta"));
  var sw = Stopwatch.StartNew();
  for (var i = 0; i < count; ++i)
  {
    bytes[0] = (byte)i;
    writer.WriteAllBytes(PathOf($"meta/{i % 8}.json"), bytes);
    provider.SyncDirectory(PathOf("meta"));
    if (i % 4 == 3)
    {
      provider.DeleteFile(PathOf($"meta/{(i + 1) % 8}.json"));
      provider.SyncDirectory(PathOf("meta"));
    }
  }
  return count / sw.Elapsed.TotalSeconds;
}

// Commits under synchronous=FULL while a merge writes a large file without syncing it.
(string, double)[] WalUnderLoad(IFileStreamProvider provider, long mergeSize)
{
  var done = 0;
  var merge = Task.Run(() =>
  {
    var chunk = new byte[1 << 20];
    new Random(3).NextBytes(chunk);
    using var stream = Create(provider, "merge");
    for (long written = 0; written < mergeSize; written += chunk.Length)
    {
      stream.Write(chunk);
      stream.Flush(false);
    }
    stream.Flush(true);
    Volatile.Write(ref done, 1);
  });
  var record = new byte[1024];
  var times = new List<double>();
  var mergeTime = Stopwatch.StartNew();
  using (var stream = Create(provider, "wal", 4096))
  {
    var sw = Stopwatch.StartNew();
    while (Volatile.Read(ref done) == 0)
    {
      var start = Stopwatch.GetTimestamp();
      stream.Write(record);
      stream.Flush(true);
      times.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
    }
    merge.Wait();
    var rate = times.Count / sw.Elapsed.TotalSeconds;
    var mergeRate = mergeSize / 1e6 / mergeTime.Elapsed.TotalSeconds;
    times.Sort();
    return [
      ("loaded wal commits/s", rate),
      ("loaded wal p50 us", times.Count == 0 ? 0 : times[times.Count / 2]),
      ("loaded wal p99 us", times.Count == 0 ? 0 : times[(int)(times.Count * 0.99)]),
      ("loaded merge MB/s", mergeRate),
    ];
  }
}

void OpenCost(long journalSize)
{
  if (Directory.Exists(root))
    Directory.Delete(root, true);
  Directory.CreateDirectory(root);
  var path = Path.Combine(root, "open.ztdb");
  var options = new SingleFileOptions { JournalSize = journalSize };
  using (var provider = SingleFileStreamProvider.Open(path, options))
  {
    for (var i = 0; i < 20; ++i)
    {
      using var stream = provider.CreateFileStream($"data/{i}", FileMode.Create, FileAccess.Write, FileShare.None);
      stream.Write(new byte[1000]);
      stream.Flush(true);
    }
  }
  var times = new List<double>();
  for (var i = 0; i < 60; ++i)
  {
    var sw = Stopwatch.StartNew();
    using (var provider = SingleFileStreamProvider.Open(path, options))
      provider.ReadAllBytes("data/7");
    times.Add(sw.Elapsed.TotalMilliseconds);
  }
  times.Sort();
  Console.WriteLine($"journal {journalSize / 1024} KiB: open, one read, close: median {times[times.Count / 2]:N3} ms, min {times[0]:N3} ms");
  Directory.Delete(root, true);
}
