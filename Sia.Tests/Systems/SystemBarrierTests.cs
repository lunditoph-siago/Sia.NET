namespace Sia.Tests.Systems;

public class SystemBarrierTests
{
    [Fact]
    public void FailedSubmissionRunsCleanupBeforeRethrowing()
    {
        using var world = new World();
        var failure = new InvalidOperationException("submit");
        var calls = 0;
        var system = new FSystemWithBarrier((_, _, _, barrier) => {
            barrier!.AddCallback(_ => calls++);
            throw failure;
        });

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => system.Execute(new(world), world)));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void FailedSubmissionDrainsAcceptedWorkAndReportsCleanupFailureLast()
    {
        using var runner = new ParallelRunner(1);
        using var world = new World();
        var failure = new InvalidOperationException("submit");
        var worker = new InvalidOperationException("work");
        var cleanup = new ArgumentException("cleanup");
        var calls = new List<string>();
        var system = new FSystemWithBarrier((_, _, runner, barrier) => {
            runner.Run(() => {
                calls.Add("work");
                throw worker;
            }, barrier);
            barrier!.AddCallback(_ => throw cleanup);
            barrier.AddCallback(_ => calls.Add("cleanup"));
            throw failure;
        }, runner);

        var thrown = Assert.Throws<AggregateException>(() => system.Execute(new(world), world));
        Assert.Equal([failure, worker, cleanup], thrown.InnerExceptions);
        Assert.Equal(["work", "cleanup"], calls);
    }

    [Fact]
    public async Task SingleWorkerCanExecuteNestedSynchronousGroups()
    {
        using var runner = new ParallelRunner(1);
        using var world = new World();
        var calls = 0;
        var system = new FSystemWithBarrier((_, _, runner, barrier) => {
            runner.Run(() => calls++, barrier);
            barrier!.Wait();
            runner.Run(() => calls++, barrier);
        }, runner);

        var completion = RunnerBarrier.Get();
        runner.Run(() => system.Execute(new(world), world), completion);
        await Task.Run(completion.WaitAndReturn).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, calls);
    }

    private sealed class FailingRunner(Exception failure) : IRunner
    {
        public int Cleanups { get; private set; }

        public void Run<TData>(int taskCount, in TData data, GroupAction<TData> action, RunnerBarrier? barrier = null)
        {
            barrier!.AddCallback(_ => Cleanups++);
            throw failure;
        }

        public void Run(int taskCount, GroupAction action, RunnerBarrier? barrier = null) => throw new NotSupportedException();
        public void Run(Action action, RunnerBarrier? barrier = null) => throw new NotSupportedException();
        public void Run<TData>(in TData data, InAction<TData> action, RunnerBarrier? barrier = null) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class IncrementSystem(IRunner runner) : ParallelSystemBase<int>(runner: runner)
    {
        protected override void HandleSlice(in WorldContext context, ref int value) => value++;
    }

    [Fact]
    public void ParallelSystemCleansUpAfterRunnerRejectsSubmission()
    {
        using var world = new World();
        world.Create(HList.From(1));
        var failure = new InvalidOperationException("runner");
        using var runner = new FailingRunner(failure);
        var system = new IncrementSystem(runner);

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => system.Execute(new(world), world)));
        Assert.Equal(1, runner.Cleanups);
    }
}
