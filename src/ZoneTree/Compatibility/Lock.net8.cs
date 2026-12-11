#if NET8_0 || NET7_0 || NET6_0
namespace System.Threading;

#pragma warning disable CS9216, CA2002

internal sealed class Lock
{
  // The lock statement takes this monitor too, through EnterScope.
  public void Enter() => Monitor.Enter(this);

  public void Exit() => Monitor.Exit(this);

  public bool IsHeldByCurrentThread => Monitor.IsEntered(this);

  public Scope EnterScope()
  {
    Monitor.Enter(this);
    return new Scope(this);
  }

  public readonly ref struct Scope
  {
    readonly Lock Target;

    internal Scope(Lock target)
    {
      Target = target;
    }

    public void Dispose()
    {
      Monitor.Exit(Target);
    }
  }
}

#pragma warning restore CS9216, CA2002
#endif
