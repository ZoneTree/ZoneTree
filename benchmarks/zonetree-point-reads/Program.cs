using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using ZoneTree;
using ZoneTree.Comparers;
using ZoneTree.Options;

// Random point reads of a transactional tree whose disk segments hold rows and index
// entries, with and without a key prefix provider. Keys are shaped like an embedded SQL
// database's: a table tag and a big-endian row id, or an index tag and an e-mail address
// that shares its first bytes with every other.
//   dotnet run -c Release -- [rows] [reads] [data directory]
var rows = args.Length > 0 ? int.Parse(args[0]) : 1_000_000;
var reads = args.Length > 1 ? int.Parse(args[1]) : 200_000;
var root = args.Length > 2 ? args[2] : Path.Combine(AppContext.BaseDirectory, "point-reads-data");

static byte[] RowKey(long id)
{
  var key = new byte[9];
  key[0] = (byte)'r';
  BinaryPrimitives.WriteInt64BigEndian(key.AsSpan(1), id);
  return key;
}

static byte[] IndexKey(long id) => Encoding.ASCII.GetBytes($"iuser{id}@example.com");

foreach (var withPrefixes in new[] { false, true })
{
  var directory = Path.Combine(root, withPrefixes ? "prefixes" : "plain");
  if (Directory.Exists(directory))
    Directory.Delete(directory, true);
  var factory = new ZoneTreeFactory<byte[], byte[]>()
      .SetDataDirectory(directory)
      .ConfigureWriteAheadLogOptions(x => x.Mode = WriteAheadLogMode.None)
      .ConfigureDiskSegmentOptions(x => x.DefaultSparseArrayStepSize = 64);
  if (withPrefixes)
    factory.SetKeyPrefixProvider(new LeadingBytesPrefix());
  using var tree = factory.OpenOrCreateTransactional();
  var random = new Random(42);
  for (var batch = 0; batch < rows; batch += 10_000)
  {
    using var tx = tree.BeginTransaction();
    for (var id = batch; id < Math.Min(rows, batch + 10_000); ++id)
    {
      var value = new byte[100];
      random.NextBytes(value);
      tx.Upsert(RowKey(id), value);
      tx.Upsert(IndexKey(id), RowKey(id));
    }
    tx.Commit();
  }
  using (var maintainer = tree.CreateMaintainer())
  {
    maintainer.EvictToDisk();
    maintainer.WaitForBackgroundThreads();
  }
  var ids = Enumerable.Range(0, reads).Select(_ => (long)random.Next(rows)).ToArray();
  var rowKeys = ids.Select(RowKey).ToArray();
  var indexKeys = ids.Select(IndexKey).ToArray();
  long sink = 0;
  void Read(byte[][] keys)
  {
    using var tx = tree.BeginReadOnlyTransaction();
    foreach (var key in keys)
    {
      if (tx.TryGet(in key, out var value))
        sink += value.Length;
    }
  }
  Read(rowKeys);
  Read(indexKeys);
  foreach (var (name, keys) in new[] { ("row", rowKeys), ("index entry", indexKeys) })
  {
    var best = double.MaxValue;
    for (var i = 0; i < 3; ++i)
    {
      var sw = Stopwatch.StartNew();
      Read(keys);
      best = Math.Min(best, sw.Elapsed.TotalNanoseconds / keys.Length);
    }
    Console.WriteLine($"{(withPrefixes ? "prefixes" : "no prefixes"),-12} {name,-12} {best,8:N0} ns per read");
  }
  GC.KeepAlive(sink);
}

/// <summary>
/// The first 16 bytes of a key, big-endian and zero padded: the order of lexicographic byte order.
/// </summary>
sealed class LeadingBytesPrefix : IKeyPrefixProvider<byte[]>
{
  public KeyPrefix GetPrefix(in byte[] key)
  {
    Span<byte> bytes = stackalloc byte[16];
    bytes.Clear();
    key.AsSpan(0, Math.Min(key.Length, 16)).CopyTo(bytes);
    return new KeyPrefix(
        BinaryPrimitives.ReadUInt64BigEndian(bytes),
        BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]));
  }
}
