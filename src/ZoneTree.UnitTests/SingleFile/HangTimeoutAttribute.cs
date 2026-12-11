using System.Runtime.ExceptionServices;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using NUnit.Framework.Internal.Commands;

namespace ZoneTree.UnitTests.SingleFile;

/// <summary>
/// Fails a test that runs past the limit, so that a deadlock fails the test instead of blocking the whole run:
/// the test method runs on a background thread, which is left blocked when it does not finish. NUnit's Timeout
/// attribute does nothing on .NET Core.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class HangTimeoutAttribute : NUnitAttribute, IWrapSetUpTearDown
{
  readonly int Seconds;

  public HangTimeoutAttribute(int seconds)
  {
    Seconds = seconds;
  }

  public TestCommand Wrap(TestCommand command) => new HangTimeoutCommand(command, Seconds);

  sealed class HangTimeoutCommand : DelegatingTestCommand
  {
    readonly int Seconds;

    public HangTimeoutCommand(TestCommand inner, int seconds)
        : base(inner)
    {
      Seconds = seconds;
    }

    public override TestResult Execute(TestExecutionContext context)
    {
      TestResult result = null;
      ExceptionDispatchInfo error = null;
      var thread = new Thread(() =>
      {
        try
        {
          result = innerCommand.Execute(context);
        }
        catch (Exception e)
        {
          error = ExceptionDispatchInfo.Capture(e);
        }
      })
      {
        IsBackground = true,
        Name = "Test " + context.CurrentTest.Name,
      };
      thread.Start();
      if (!thread.Join(TimeSpan.FromSeconds(Seconds)))
      {
        context.CurrentResult.SetResult(ResultState.Failure,
            $"The test did not finish in {Seconds} s: it hangs, and its thread stays blocked.");
        return context.CurrentResult;
      }
      error?.Throw();
      return result;
    }
  }
}
