namespace Sia.Tests.Runners;

public class CurrentThreadRunnerTests
{
    [Fact]
    public void Run_ExecutesInlineAndLeavesTheBarrierToTheCaller()
    {
        using var runner = CurrentThreadRunner.Instance;
        var barrier = RunnerBarrier.Get();
        barrier.AddParticipants(1);
        var thread = Environment.CurrentManagedThreadId;
        var calls = new List<(int Thread, int Value)>();
        (int, int) range = default;
        (int Data, (int, int) Range) group = default;

        runner.Run(() => calls.Add((Environment.CurrentManagedThreadId, 0)));
        runner.Run(42, (in value) => calls.Add((Environment.CurrentManagedThreadId, value)), barrier);
        runner.Run(10, slice => range = slice);
        runner.Run(10, 99, (in value, slice) => group = (value, slice), barrier);

        Assert.Equal([(thread, 0), (thread, 42)], calls);
        Assert.Equal((0, 10), range);
        Assert.Equal((99, (0, 10)), group);
        Assert.Equal(1, barrier.ParticipantCount);
        barrier.Signal();
        barrier.WaitAndReturn();
    }
}
