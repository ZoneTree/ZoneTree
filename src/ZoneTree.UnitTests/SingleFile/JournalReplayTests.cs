using System.Buffers.Binary;
using System.Text;
using ZoneTree.AbstractFileStream.SingleFile;
using ZoneTree.Exceptions;

namespace ZoneTree.UnitTests.SingleFile;

/// <summary>Replays handcrafted journals: torn groups, gaps, and damage that no crash explains.</summary>
[HangTimeout(120)]
public sealed class JournalReplayTests
{
  const long Epoch = 3;

  static byte[] GroupStart(long group, long durable)
  {
    var op = new byte[17];
    op[0] = (byte)JournalOp.GroupStart;
    BinaryPrimitives.WriteInt64LittleEndian(op.AsSpan(1), group);
    BinaryPrimitives.WriteInt64LittleEndian(op.AsSpan(9), durable);
    return op;
  }

  static byte[] MakeDirectory(string name)
  {
    var bytes = Encoding.UTF8.GetBytes(name);
    var op = new byte[3 + bytes.Length];
    op[0] = (byte)JournalOp.MakeDirectory;
    BinaryPrimitives.WriteUInt16LittleEndian(op.AsSpan(1), (ushort)bytes.Length);
    bytes.CopyTo(op, 3);
    return op;
  }

  static int Put(byte[] region, int position, long sequence, byte[] operations, long epoch = Epoch)
  {
    var total = ContainerFormat.RecordHeaderSize + operations.Length + ContainerFormat.RecordTrailerSize;
    var span = region.AsSpan(position, total);
    BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)total);
    BinaryPrimitives.WriteUInt32LittleEndian(span[4..], ContainerFormat.RecordMagic);
    BinaryPrimitives.WriteInt64LittleEndian(span[8..], epoch);
    BinaryPrimitives.WriteInt64LittleEndian(span[16..], sequence);
    operations.CopyTo(span[24..]);
    BinaryPrimitives.WriteUInt64LittleEndian(span[(total - 8)..], ContainerFormat.Hash(span[..(total - 8)]));
    return position + total;
  }

  /// <summary>
  /// Group 0 holds directories a and b; group 1 holds c, d and e; group 2 holds f. Group 2 started while group 1's
  /// sync ran, so it claims only group 0 durable.
  /// </summary>
  static byte[] Journal(int durableBeforeGroup2 = 3)
  {
    var region = new byte[16 * 1024];
    var position = Put(region, 0, 1, GroupStart(0, 0));
    position = Put(region, position, 2, MakeDirectory("a"));
    Put(region, position, 3, MakeDirectory("b"));
    position = Put(region, 4096, 4, GroupStart(1, 3));
    position = Put(region, position, 5, MakeDirectory("c"));
    position = Put(region, position, 6, MakeDirectory("d"));
    Put(region, position, 7, MakeDirectory("e"));
    position = Put(region, 8192, 8, GroupStart(2, durableBeforeGroup2));
    Put(region, position, 9, MakeDirectory("f"));
    return region;
  }

  static int RecordOffset(byte[] region, int position, int index)
  {
    for (var i = 0; i < index; ++i)
      position += (int)BinaryPrimitives.ReadUInt32LittleEndian(region.AsSpan(position));
    return position;
  }

  [Test]
  public void ACompleteJournalReplaysEveryGroup()
  {
    var state = new JournalState();
    var result = state.Replay(Journal(), Epoch, 1, "test");
    Assert.That(state.Directories, Is.EquivalentTo(new[] { "a", "b", "c", "d", "e", "f" }));
    Assert.That(result.LastSequence, Is.EqualTo(9));
    Assert.That(result.LastGroup, Is.EqualTo(2));
  }

  [Test]
  public void ATornRecordEndsTheReplayEvenWhenLaterRecordsAreValid()
  {
    var region = Journal();
    // Record 6 (directory d) is torn; records 7, 8 and 9 are intact but must not apply after the gap.
    region[RecordOffset(region, 4096, 2) + 30] ^= 1;
    var state = new JournalState();
    var result = state.Replay(region, Epoch, 1, "test");
    Assert.That(state.Directories, Is.EquivalentTo(new[] { "a", "b", "c" }));
    Assert.That(result.LastSequence, Is.EqualTo(5));
  }

  [Test]
  public void ATornGroupTailEndsTheReplayBeforeTheNextGroup()
  {
    var region = Journal();
    region[RecordOffset(region, 4096, 3) + 30] ^= 1;
    var state = new JournalState();
    state.Replay(region, Epoch, 1, "test");
    Assert.That(state.Directories, Is.EquivalentTo(new[] { "a", "b", "c", "d" }));
  }

  [Test]
  public void AValidRecordOfTheEpochAfterTheReplayIsATornSuffix()
  {
    var region = Journal();
    // Record 6 is torn, and records 7, 8 and 9 outlived it.
    region[RecordOffset(region, 4096, 2) + 30] ^= 1;
    Assert.That(new JournalState().Replay(region, Epoch, 1, "test").HasTornSuffix, Is.True);
    Assert.That(new JournalState().Replay(Journal(), Epoch, 1, "test").HasTornSuffix, Is.False);
    // Records of an older epoch are what a checkpoint left behind.
    var older = Journal();
    Put(older, 12288, 10, GroupStart(3, 9), epoch: Epoch - 1);
    Assert.That(new JournalState().Replay(older, Epoch, 1, "test").HasTornSuffix, Is.False);
  }

  [Test]
  public void RecordsOfAnotherEpochAreIgnored()
  {
    var region = Journal();
    Put(region, 12288, 10, GroupStart(3, 9), epoch: Epoch - 1);
    var state = new JournalState();
    Assert.That(state.Replay(region, Epoch, 1, "test").LastSequence, Is.EqualTo(9));
    Assert.That(new JournalState().Replay(region, Epoch + 1, 1, "test").RecordCount, Is.Zero);
  }

  [Test]
  public void DamageInADurableGroupIsReported()
  {
    // Group 2 says records up to 7 were durable when it started, so a damaged record 5 is not a torn write.
    var region = Journal(durableBeforeGroup2: 7);
    region[RecordOffset(region, 4096, 1) + 30] ^= 1;
    Assert.Throws<SingleFileCorruptionException>(() => new JournalState().Replay(region, Epoch, 1, "test"));
  }

  [Test]
  public void AValidRecordWithMalformedOperationsIsReported()
  {
    var region = new byte[8192];
    var position = Put(region, 0, 1, GroupStart(0, 0));
    Put(region, position, 2, new byte[] { 99 });
    Assert.Throws<SingleFileCorruptionException>(() => new JournalState().Replay(region, Epoch, 1, "test"));
  }
}
