using System.Buffers.Binary;
using ZoneTree.AbstractFileStream;
using ZoneTree.Comparers;
using ZoneTree.Options;
using ZoneTree.Segments.Disk;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.UnitTests;

/// <summary>
/// Disk segment searches through key prefixes must return what full-key searches return,
/// including when many keys share a prefix.
/// </summary>
public sealed class KeyPrefixTests
{
  /// <summary>
  /// The first bytes of a key, big-endian and zero padded: an order-preserving prefix of
  /// lexicographic byte order. Fewer bytes make more keys tie.
  /// </summary>
  sealed class LeadingBytesPrefix(int byteCount) : IKeyPrefixProvider<byte[]>
  {
    public KeyPrefix GetPrefix(in byte[] key)
    {
      Span<byte> bytes = stackalloc byte[16];
      bytes.Clear();
      key.AsSpan(0, Math.Min(key.Length, byteCount)).CopyTo(bytes);
      return new KeyPrefix(
          BinaryPrimitives.ReadUInt64BigEndian(bytes),
          BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]));
    }
  }

  [Test]
  public void BoundsMatchALinearSearch()
  {
    var random = new Random(5);
    for (var round = 0; round < 200; ++round)
    {
      var length = random.Next(1, 300);
      // Few distinct values make long runs of equal prefixes; the high word varies too.
      var distinct = random.Next(1, 20);
      var prefixes = Enumerable.Range(0, length)
          .Select(_ => random.Next(distinct))
          .Order()
          .Select(x => new KeyPrefix((ulong)(x / 4), (ulong)(x % 4) * (ulong.MaxValue / 3)))
          .ToArray();
      for (var probe = 0; probe < 20; ++probe)
      {
        var x = random.Next(-1, distinct + 1);
        var prefix = x < 0
            ? new KeyPrefix(0, 0)
            : new KeyPrefix((ulong)(x / 4), (ulong)(x % 4) * (ulong.MaxValue / 3));
        var start = random.Next(0, length + 1);
        var end = random.Next(start, length + 1);
        var lower = start;
        while (lower < end && prefixes[lower] < prefix)
          ++lower;
        var upper = lower;
        while (upper < end && prefixes[upper] <= prefix)
          ++upper;
        Assert.That(KeyPrefixSearch.LowerBound(prefixes, start, end, in prefix), Is.EqualTo(lower));
        Assert.That(KeyPrefixSearch.UpperBound(prefixes, start, end, in prefix), Is.EqualTo(upper));
      }
    }
  }

  sealed class IntPrefix : IKeyPrefixProvider<int>
  {
    public KeyPrefix GetPrefix(in int key) => new((ulong)(uint)(key ^ int.MinValue) >> 3, 0);
  }

  [Test]
  public void VersionedKeyPrefixesKeepTheKeyOrder()
  {
    var comparer = new VersionedKeyComparer<int>(new Int32ComparerAscending());
    var provider = new VersionedKeyPrefixProvider<int>(new IntPrefix());
    var keys = new List<VersionedKey<int>>
    {
      VersionedKey<int>.Clock,
      VersionedKey<int>.TransactionStatus(1),
      VersionedKey<int>.TransactionStatus(long.MaxValue),
    };
    foreach (var user in new[] { int.MinValue, int.MinValue + 1, -9, -1, 0, 1, 7, 8, 9, int.MaxValue })
    {
      foreach (var version in new[] { 0L, 1, 2, 100, long.MaxValue })
        keys.Add(VersionedKey<int>.Data(user, version));
    }
    foreach (var x in keys)
    {
      foreach (var y in keys)
      {
        var order = comparer.Compare(in x, in y);
        var prefixOrder = provider.GetPrefix(in x).CompareTo(provider.GetPrefix(in y));
        if (order == 0)
          Assert.That(prefixOrder, Is.Zero);
        else if (prefixOrder != 0)
          Assert.That(Math.Sign(prefixOrder), Is.EqualTo(Math.Sign(order)));
      }
    }
  }

  /// <summary>
  /// Keys whose prefixes tie: groups that share their first 20 bytes, keys that extend
  /// one another, and keys shorter than a prefix.
  /// </summary>
  static List<byte[]> CreateKeys()
  {
    var keys = new List<byte[]>();
    for (var i = 0; i < 1200; ++i)
      keys.Add(System.Text.Encoding.ASCII.GetBytes($"a-shared-prefix-of-20-{i:D5}"));
    for (var i = 0; i < 600; ++i)
      keys.Add(System.Text.Encoding.ASCII.GetBytes($"b{i:D4}"));
    for (var i = 0; i < 40; ++i)
    {
      // [c, i], [c, i, 0], [c, i, 0, 0], ...: each extends the one before.
      for (var zeros = 0; zeros < 20; zeros += 3)
      {
        var key = new byte[2 + zeros];
        key[0] = (byte)'c';
        key[1] = (byte)i;
        keys.Add(key);
      }
    }
    keys.Sort((x, y) => x.AsSpan().SequenceCompareTo(y));
    return keys;
  }

  /// <summary>
  /// A key between every two keys and around the ends: a byte appended to a key, a key
  /// with its last byte lowered, and keys outside the range.
  /// </summary>
  static IEnumerable<byte[]> CreateProbes(List<byte[]> keys)
  {
    yield return [];
    yield return [0];
    yield return [0xFF, 0xFF];
    foreach (var key in keys)
    {
      yield return key;
      yield return [.. key, 0];
      yield return [.. key, 0xFF];
      if (key.Length > 0 && key[^1] > 0)
      {
        var lowered = key.ToArray();
        --lowered[^1];
        yield return lowered;
      }
    }
  }

  [Test]
  public void DiskSegmentSearchesMatchFullKeySearches(
      [Values(0, 1, 2, 16)] int prefixBytes,
      [Values(0, 1, 16, 64)] int sparseStep,
      [Values] DiskSegmentMode mode)
  {
    var comparer = new BytesLexicographicComparerAscending();
    using var tree = new ZoneTreeFactory<byte[], byte[]>(new InMemoryFileStreamProvider())
        .SetDataDirectory("prefix-search")
        .SetComparer(comparer)
        .SetKeyPrefixProvider(new LeadingBytesPrefix(prefixBytes))
        .Configure(options => options.AllowUnsafeOptionValues = true)
        .ConfigureWriteAheadLogOptions(options => options.Mode = WriteAheadLogMode.None)
        .ConfigureDiskSegmentOptions(options =>
        {
          options.Mode = mode;
          options.DefaultSparseArrayStepSize = sparseStep;
          options.CompressionBlockSize = 4096;
          options.MinimumRecordCount = 300;
          options.MaximumRecordCount = 700;
        })
        .OpenOrCreate();
    var keys = CreateKeys();
    foreach (var key in keys)
      tree.Upsert(key, [.. key, 1]);
    tree.Maintenance.MoveMutableSegmentForward();
    tree.Maintenance.StartMergeOperation().Join();
    var segment = tree.Maintenance.DiskSegment;
    Assert.That(segment.Length, Is.EqualTo(keys.Count));
    if (mode == DiskSegmentMode.MultiPartDiskSegment)
      Assert.That(segment.GetPartCount(), Is.GreaterThan(1));

    // Twice: the first pass fills the prefixes, the second reads them.
    for (var pass = 0; pass < 2; ++pass)
    {
      foreach (var probe in CreateProbes(keys))
      {
        var first = keys.FindIndex(x => comparer.Compare(in x, in probe) >= 0);
        if (first < 0)
          first = keys.Count;
        var last = keys.FindLastIndex(x => comparer.Compare(in x, in probe) <= 0);
        var found = first < keys.Count && comparer.Compare(keys[first], in probe) == 0;
        var name = Convert.ToHexString(probe);
        Assert.That(segment.GetFirstGreaterOrEqualPosition(in probe), Is.EqualTo(first), $"forward {name}");
        Assert.That(segment.SeekEntry(in probe, out var seekKey, out var seekValue), Is.EqualTo(first), $"seek {name}");
        if (first < keys.Count)
        {
          Assert.That(seekKey, Is.EqualTo(keys[first]), $"seek key {name}");
          Assert.That(seekValue, Is.EqualTo((byte[])[.. keys[first], 1]), $"seek value {name}");
          segment.GetEntry(first, out var entryKey, out var entryValue);
          Assert.That(entryKey, Is.EqualTo(keys[first]), $"entry key {name}");
          Assert.That(entryValue, Is.EqualTo((byte[])[.. keys[first], 1]), $"entry value {name}");
        }
        Assert.That(segment.GetLastSmallerOrEqualPosition(in probe), Is.EqualTo(last), $"reverse {name}");
        Assert.That(tree.ContainsKey(probe), Is.EqualTo(found), $"contains {name}");
        Assert.That(tree.TryGet(probe, out var value), Is.EqualTo(found), $"lookup {name}");
        if (found)
          Assert.That(value, Is.EqualTo((byte[])[.. probe, 1]));
      }
    }

    using var iterator = tree.CreateIterator();
    foreach (var probe in CreateProbes(keys).Take(400))
    {
      var first = keys.FindIndex(x => comparer.Compare(in x, in probe) >= 0);
      iterator.Seek(probe);
      Assert.That(iterator.Next(), Is.EqualTo(first >= 0));
      if (first >= 0)
        Assert.That(iterator.CurrentKey, Is.EqualTo(keys[first]));
    }
  }

  [Test]
  public void ReopenedSegmentsSearchThroughPrefixes([Values(1, 16)] int prefixBytes)
  {
    var provider = new InMemoryFileStreamProvider();
    ZoneTreeFactory<byte[], byte[]> CreateFactory() => new ZoneTreeFactory<byte[], byte[]>(provider)
        .SetDataDirectory("prefix-reopen")
        .SetKeyPrefixProvider(new LeadingBytesPrefix(prefixBytes))
        .ConfigureWriteAheadLogOptions(options => options.Mode = WriteAheadLogMode.None)
        .ConfigureDiskSegmentOptions(options => options.DefaultSparseArrayStepSize = 8);
    var keys = CreateKeys();
    using (var tree = CreateFactory().OpenOrCreate())
    {
      foreach (var key in keys)
        tree.Upsert(key, key);
      tree.Maintenance.MoveMutableSegmentForward();
      tree.Maintenance.StartMergeOperation().Join();
    }
    // The sparse array loads from its file and gets its prefixes on open.
    using var reopened = CreateFactory().OpenOrCreate();
    foreach (var probe in CreateProbes(keys))
    {
      var found = keys.Exists(x => x.AsSpan().SequenceEqual(probe));
      Assert.That(reopened.TryGet(probe, out var value), Is.EqualTo(found));
      if (found)
        Assert.That(value, Is.EqualTo(probe));
    }
  }
}
