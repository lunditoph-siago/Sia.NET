namespace Sia.Tests.Runners;

public class ParallelRunnerTests
{
    [Fact]
    public async Task Run_JoinsPlainAndTypedJobsBeforeDisposal()
    {
        Assert.Equal(Environment.ProcessorCount, ParallelRunner.Default.DegreeOfParallelism);
        using var runner = new ParallelRunner(4);
        var barrier = RunnerBarrier.Get();
        var count = 0;
        var result = 0;

        for (var i = 0; i < 20; ++i) {
            runner.Run(() => Interlocked.Increment(ref count), barrier);
        }
        runner.Run(42, (in value) => result = value, barrier);
        await BlockingTask.Run(barrier.WaitAndReturn).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(20, count);
        Assert.Equal(42, result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(100)]
    [InlineData(101)]
    public async Task GroupJobs_VisitEachIndexOnceWithAndWithoutData(int total)
    {
        using var runner = new ParallelRunner(4);
        var barrier = RunnerBarrier.Get();
        var plain = new int[total];
        var typed = new int[total];

        runner.Run(total, range => Visit(plain, range), barrier);
        runner.Run(total, typed, static (in counts, range) => Visit(counts, range), barrier);
        await BlockingTask.Run(barrier.WaitAndReturn).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.All(plain, count => Assert.Equal(1, count));
        Assert.All(typed, count => Assert.Equal(1, count));

        static void Visit(int[] counts, (int From, int To) range)
        {
            Assert.True(range.From < range.To);
            for (var i = range.From; i < range.To; ++i) {
                Interlocked.Increment(ref counts[i]);
            }
        }
    }

    [Fact]
    public void GroupJobs_CompleteWithoutABarrier()
    {
        using var runner = new ParallelRunner(4);
        const int total = 50;
        using var countdown = new CountdownEvent(total);
        var counts = new int[total];

        runner.Run(total, range => {
            for (var i = range.Item1; i < range.Item2; ++i) {
                Interlocked.Increment(ref counts[i]);
                countdown.Signal();
            }
        });

        Assert.True(countdown.Wait(TimeSpan.FromSeconds(5)));
        Assert.All(counts, count => Assert.Equal(1, count));
    }

    [Fact]
    public async Task FailedJob_PropagatesThroughTheBarrier()
    {
        using var runner = new ParallelRunner(2);
        var barrier = RunnerBarrier.Get();
        var failure = new InvalidOperationException("parallel error");
        runner.Run(() => throw failure, barrier);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => BlockingTask.Run(barrier.WaitAndReturn).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Same(failure, error);
    }
}
