namespace Sia.Tests.Entities;

public class QueryRecordingTests
{
    [Fact]
    public void Record_RejectsIncompleteAndExcessWorkWithoutOverwritingGuards()
    {
        using var world = new World();
        world.Create(HList.From(1));
        world.Create(HList.From(2));
        world.Create(HList.From(3, true));
        world.Create(HList.From(4, false));
        var query = world.Query(Matchers.Of<int>());
        int[] output = [-1, 0, 0, 0, 0, -1];

        Reject<InvalidOperationException>((0, 3));
        Reject<InvalidOperationException>((0, 4), (0, 1));
        Reject<ArgumentOutOfRangeException>((0, 5));

        Record((2, 4), (0, 2));
        Assert.Equal(new[] { -1, 3, 4, 1, 2, -1 }, output);

        void Reject<TException>(params (int From, int To)[] ranges)
            where TException : Exception
        {
            Assert.Throws<TException>(() => Record(ranges));
            Assert.Equal(-1, output[0]);
            Assert.Equal(-1, output[^1]);
        }

        void Record(params (int From, int To)[] ranges)
        {
            using var runner = new RangeRunner(ranges);
            query.Record(output.AsSpan(1, 4),
                static (Entity entity, out int value) => value = entity.Get<int>(), runner, barrier: null);
        }
    }

    private sealed class RangeRunner((int From, int To)[] ranges) : IRunner
    {
        public void Run(Action action, RunnerBarrier? barrier) => action();

        public void Run<TData>(in TData data, InAction<TData> action, RunnerBarrier? barrier)
            => action(data);

        public void Run(int taskCount, GroupAction action, RunnerBarrier? barrier)
        {
            foreach (var range in ranges) action(range);
        }

        public void Run<TData>(int taskCount, in TData data, GroupAction<TData> action, RunnerBarrier? barrier)
        {
            foreach (var range in ranges) action(data, range);
        }

        public void Dispose() { }
    }
}
