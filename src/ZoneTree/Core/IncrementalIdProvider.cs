namespace ZoneTree.Core;

public sealed class IncrementalIdProvider : IIncrementalIdProvider
{
  long lastId;

  public long LastId => Volatile.Read(ref lastId);

  public long NextId()
  {
    return Interlocked.Increment(ref lastId);
  }

  /// <summary>
  /// Returns the first of the next count ids, which are consecutive.
  /// </summary>
  public long NextIds(int count)
  {
    return Interlocked.Add(ref lastId, count) - count + 1;
  }

  public void SetNextId(long id)
  {
    Interlocked.Exchange(ref lastId, id - 1);
  }
}
