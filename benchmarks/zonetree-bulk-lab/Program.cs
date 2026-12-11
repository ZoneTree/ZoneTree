using System.Diagnostics;
using ZoneTree;
using ZoneTree.Options;
using ZoneTree.Transactional;

// One large transaction, written the way a bulk load writes it: several threads put
// keys in random order while one thread reads other keys for update, as a unique
// check does. Prints the time per key of the writes and of the commit. A batch size above
// zero writes with UpsertMany, each batch sorted; zero writes one Upsert per key.
//   dotnet run -c Release -- [keys] [writer threads] [repeats] [data directory] [wal mode] [batch size]
var keys = args.Length > 0 ? int.Parse(args[0]) : 4_000_000;
var writers = args.Length > 1 ? int.Parse(args[1]) : 8;
var repeats = args.Length > 2 ? int.Parse(args[2]) : 3;
var directory = args.Length > 3 ? args[3] : "data";
var mode = args.Length > 4 ? Enum.Parse<WriteAheadLogMode>(args[4], true) : WriteAheadLogMode.Shared;
var batchSize = args.Length > 5 ? int.Parse(args[5]) : 256;
Console.WriteLine($"keys={keys:N0}; writers={writers}; wal={mode}; batch={batchSize}; data={Path.GetFullPath(directory)}");

// A random permutation, so the written keys arrive out of order.
var order = Enumerable.Range(0, keys).Select(i => (long)i).ToArray();
new Random(42).Shuffle(order);
var value = new byte[100];
for (var r = 0; r < repeats; ++r)
{
  if (Directory.Exists(directory))
    Directory.Delete(directory, true);
  using var tree = new ZoneTreeFactory<long, byte[]>()
      .SetDataDirectory(directory)
      .ConfigureWriteAheadLogOptions(x => x.Mode = mode)
      .OpenOrCreateTransactional();
  using var maintainer = tree.CreateMaintainer();
  var transaction = tree.BeginTransaction();
  var watch = Stopwatch.StartNew();
  var written = 0;
  var threads = Enumerable.Range(0, writers).Select(w => new Thread(() =>
  {
    if (batchSize <= 0)
    {
      for (var i = w; i < keys; i += writers)
      {
        var key = order[i];
        transaction.Upsert(in key, in value);
      }
    }
    else
    {
      var batch = new long[batchSize];
      var values = Enumerable.Repeat(value, batchSize).ToArray();
      var count = 0;
      for (var i = w; i < keys; i += writers)
      {
        batch[count++] = order[i];
        if (count == batchSize || i + writers >= keys)
        {
          Array.Sort(batch, 0, count);
          transaction.UpsertMany(batch.AsSpan(0, count), values.AsSpan(0, count));
          count = 0;
        }
      }
    }
    Interlocked.Increment(ref written);
  })).ToList();
  // Reads keys outside the written ones, each protected for update, until the writers end.
  var reads = 0L;
  threads.Add(new Thread(() =>
  {
    while (Volatile.Read(ref written) < writers)
    {
      var key = keys + order[reads % keys];
      transaction.TryGetForUpdate(in key, out _);
      ++reads;
    }
  }));
  threads.ForEach(x => x.Start());
  threads.ForEach(x => x.Join());
  var write = watch.Elapsed;
  transaction.Commit();
  var total = watch.Elapsed;
  Console.WriteLine(
      $"write {write.TotalNanoseconds / keys,6:N0} ns/key, commit {(total - write).TotalNanoseconds / keys,5:N0} ns/key, " +
      $"{keys / total.TotalSeconds,12:N0} keys/s, {reads:N0} reads for update");
  transaction.Dispose();
  maintainer.WaitForBackgroundThreads();
}
if (Directory.Exists(directory))
  Directory.Delete(directory, true);
