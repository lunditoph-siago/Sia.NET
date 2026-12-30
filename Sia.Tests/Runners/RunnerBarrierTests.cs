namespace Sia.Tests.Runners;

public class RunnerBarrierTests
{
    [Fact]
    public async Task WaitAndReturn_RunsCallbacksOnceAfterBothParticipantsSignal()
    {
        var barrier = RunnerBarrier.Get();
        var data = new object();
        var calls = new List<object?>();
        barrier.AddParticipants(2);
        barrier.AddCallback(calls.Add);
        barrier.AddCallback(calls.Add, data);

        var wait = BlockingTask.Run(barrier.WaitAndReturn);
        await Task.Run(barrier.Signal);
        try {
            Assert.False(wait.IsCompleted);
            Assert.Empty(calls);
        }
        finally {
            barrier.Signal();
        }
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Collection(calls, Assert.Null, value => Assert.Same(data, value));
    }

    [Fact]
    public async Task WaitAndReturn_RunsCleanupBeforeRethrowingParticipantFailure()
    {
        var barrier = RunnerBarrier.Get();
        var failure = new InvalidOperationException("test error");
        var cleaned = false;
        barrier.AddParticipants(1);
        barrier.AddCallback(_ => cleaned = true);

        await Task.Run(() => barrier.Throw(failure));
        var error = Assert.Throws<InvalidOperationException>(barrier.WaitAndReturn);

        Assert.Same(failure, error);
        Assert.True(cleaned);
    }

    [Fact]
    public void WaitAndReturn_AggregatesParticipantAndCallbackFailuresInOrder()
    {
        var barrier = RunnerBarrier.Get();
        var first = new InvalidOperationException("first participant");
        var second = new InvalidOperationException("second participant");
        var callbackA = new InvalidOperationException("callback A");
        var callbackB = new InvalidOperationException("callback B");
        var calls = new List<string>();
        barrier.AddParticipants(2);
        barrier.AddCallback(_ => {
            calls.Add("A");
            barrier.AddCallback(_ => calls.Add("C"));
            throw callbackA;
        });
        barrier.AddCallback(_ => {
            calls.Add("B");
            throw callbackB;
        });

        barrier.Throw(first);
        barrier.Throw(second);
        var error = Assert.Throws<AggregateException>(barrier.WaitAndReturn);

        Assert.Equal(["A", "B", "C"], calls);
        Assert.Collection(error.InnerExceptions,
            item => Assert.Same(first, item),
            item => Assert.Same(second, item),
            item => Assert.Same(callbackA, item),
            item => Assert.Same(callbackB, item));
    }

    [Fact]
    public async Task AddCallback_RejectsTheThirtyThirdAndKeepsAllRegisteredCallbacks()
    {
        using var runner = new ParallelRunner(1);
        var barrier = RunnerBarrier.Get();
        var calls = new List<int>();
        for (var i = 0; i < 32; ++i) {
            barrier.AddCallback(value => calls.Add((int)value!), i);
        }

        var error = Assert.Throws<InvalidOperationException>(() => barrier.AddCallback(_ => calls.Add(-1)));
        var rejectedRuns = 0;
        var submissionError = Assert.Throws<InvalidOperationException>(() =>
            runner.Run(3, _ => Interlocked.Increment(ref rejectedRuns), barrier));
        Assert.Equal(0, barrier.ParticipantCount);
        await BlockingTask.Run(barrier.WaitAndReturn).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains("32", error.Message);
        Assert.Contains("32", submissionError.Message);
        Assert.Equal(Enumerable.Range(0, 32), calls);

        var retry = RunnerBarrier.Get();
        var visited = new List<int>();
        runner.Run(3, range => {
            var (from, to) = range;
            for (var i = from; i < to; ++i) {
                visited.Add(i);
            }
        }, retry);
        await BlockingTask.Run(retry.WaitAndReturn).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([0, 1, 2], visited);
        Assert.Equal(0, rejectedRuns);
    }
}
