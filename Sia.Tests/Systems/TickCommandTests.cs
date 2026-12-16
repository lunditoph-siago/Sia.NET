using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Systems;

public sealed class TickCommandTests
{
    private readonly record struct Pipeline;
    private static readonly ScheduleLabel Label = ScheduleLabel.For<Pipeline>();

    private readonly record struct Write(int Value) : ICommand
    {
        public void Execute(World world, Entity target) => target.Get<int>() = Value;
    }

    private sealed class Probe : IAddon
    {
        public Entity Target;
        public readonly List<string> Calls = [];

        public void OnInitialize(World world) => Target = world.Create(HList.From(0));

        public void AssertCommitted(World world)
        {
            Assert.Equal(1, Target.Get<int>());
            Assert.Equal(0, world.Commands.Count);
        }
    }

    private sealed class Writer() : SystemBase(Matchers.Any)
    {
        public override void Execute(WorldContext context, IEntityQuery query)
        {
            var probe = context.World.GetAddon<Probe>();
            probe.Calls.Add("queue");
            context.World.Commands.Enqueue(CommandRequest.Create(probe.Target, new Write(1)));
        }
    }

    private sealed class Reader() : SystemBase(Matchers.Any)
    {
        public override void Execute(WorldContext context, IEntityQuery query)
        {
            var probe = context.World.GetAddon<Probe>();
            probe.Calls.Add($"read {probe.Target.Get<int>()}");
        }
    }

    private sealed class Callback(Action<WorldContext> action) : SystemBase(Matchers.Any)
    {
        public override void Execute(WorldContext context, IEntityQuery query) => action(context);
    }

    [Fact]
    public void NestedWorld_CommitsIndependentlyAndDoesNotFlushTheCaller()
    {
        using var a = new World();
        using var b = new World();
        var caller = a.AcquireAddon<Probe>();
        var other = b.AcquireAddon<Probe>();
        using var inner = SystemChain.Empty.Add<Writer>().CreateStage(b);
        using var outer = SystemChain.Empty.Add<Writer>().Add(() => new Callback(_ => {
            inner.Tick();
            other.AssertCommitted(b);
            Assert.Equal(0, caller.Target.Get<int>());
            Assert.Equal(1, a.Commands.Count);
        })).CreateStage(a);
        outer.Tick();
        caller.AssertCommitted(a);
    }

    private sealed class Reject(Exception error) : ICommand
    {
        public void Execute(World world, Entity target) => throw error;
    }

    [Fact]
    public void FailedApply_LeavesTheUnconsumedTailForTheNextTick()
    {
        using var world = new World();
        var probe = world.AcquireAddon<Probe>();
        var scheduler = world.AcquireAddon<Scheduler>();
        var error = new InvalidOperationException("executor");
        world.Commands.Enqueue(CommandRequest.Create(probe.Target, new Write(2)));
        world.Commands.Enqueue(CommandRequest.Create(probe.Target, new Reject(error)));
        world.Commands.Enqueue(CommandRequest.Create(probe.Target, new Write(1)));
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => scheduler.Tick()));
        Assert.Equal(2, probe.Target.Get<int>());
        Assert.Equal(1, world.Commands.Count);
        scheduler.Tick();
        probe.AssertCommitted(world);
    }

    [Fact]
    public void ExplicitApply_IsStillAnImmediateBarrier()
    {
        using var world = new World();
        var probe = world.AcquireAddon<Probe>();
        using var stage = SystemChain.Empty.Add<Writer>().Add(() => new Callback(context => {
            Assert.Equal(1, context.World.Commands.Apply(context.World));
            probe.AssertCommitted(world);
        })).CreateStage(world);
        stage.Tick();
        probe.AssertCommitted(world);
    }

    [Fact]
    public void StandaloneStage_CommitsAfterTheLastSystem()
    {
        using var world = new World();
        var probe = world.AcquireAddon<Probe>();
        using var stage = SystemChain.Empty.Add<Writer>().Add<Reader>().CreateStage(world);

        stage.Tick();

        Assert.Equal(["queue", "read 0"], probe.Calls);
        probe.AssertCommitted(world);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void SystemSource_DoesNotChangeVisibility(
        bool reactiveWriter, bool reactiveReader, bool tickSchedule)
    {
        using var world = new World();
        var probe = world.AcquireAddon<Probe>();
        var scheduler = world.AcquireAddon<Scheduler>();
        if (!reactiveWriter) {
            scheduler.ConfigureSchedule(Label, s => s.Add<Writer>()
                .Configure<Writer>(d => d.Before<Reader>()));
        }
        if (!reactiveReader) {
            scheduler.ConfigureSchedule(Label, s => s.Add<Reader>()
                .Configure<Reader>(d => d.After<Writer>()));
        }
        if (reactiveWriter || reactiveReader) {
            world.AcquireAddon<Reconciler>();
            world.Mount(
                (in (bool Writer, bool Reader) sources, ref Hooks _) => Schedule(
                    default(Pipeline),
                    Group(When(sources.Writer, System<Writer>()), When(sources.Reader, System<Reader>()))),
                (reactiveWriter, reactiveReader));
        }

        if (tickSchedule) scheduler.TickSchedule(Label);
        else scheduler.Tick();

        Assert.Equal(["queue", "read 0"], probe.Calls);
        probe.AssertCommitted(world);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InterruptedTick_PreservesPendingCommandsUntilTheNextSuccessfulTick(
        bool cancel, bool tickSchedule)
    {
        using var world = new World();
        using var cancellation = new CancellationTokenSource();
        var probe = world.AcquireAddon<Probe>();
        var scheduler = world.AcquireAddon<Scheduler>();
        world.AcquireAddon<Reconciler>();
        var mount = world.Mount(
            (in Unit _, ref Hooks _) => Schedule(default(Pipeline), System<Writer>()),
            default(Unit));
        var error = new InvalidOperationException();
        var interrupt = true;
        scheduler.ConfigureSchedule(Label, s => s.Add(() => new Callback(context => {
            if (!interrupt) {
                probe.Calls.Add($"retry {probe.Target.Get<int>()}");
                return;
            }
            if (!cancel) throw error;
            cancellation.Cancel();
            context.ThrowIfCancellationRequested();
        })).Configure<Callback>(d => d.After<Writer>()));

        if (cancel) {
            var exception = Assert.ThrowsAny<OperationCanceledException>(() => Tick(cancellation.Token));
            Assert.Equal(cancellation.Token, exception.CancellationToken);
        }
        else {
            Assert.Same(error, Assert.Throws<InvalidOperationException>(() => Tick(default)));
        }
        Assert.Equal(["queue"], probe.Calls);
        Assert.Equal(0, probe.Target.Get<int>());
        Assert.Equal(1, world.Commands.Count);

        interrupt = false;
        mount.Unmount();
        Tick(default);
        Assert.Equal(["queue", "retry 0"], probe.Calls);
        probe.AssertCommitted(world);

        void Tick(CancellationToken token)
        {
            if (tickSchedule) scheduler.TickSchedule(Label, token);
            else scheduler.Tick(token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedPublicStageTick_LeavesCommitToTheOutermostExecution(bool outerIsStage)
    {
        using var world = new World();
        var probe = world.AcquireAddon<Probe>();
        using var inner = SystemChain.Empty.Add<Writer>().CreateStage(world);
        var chain = SystemChain.Empty
            .Add(() => new Callback(context => inner.Tick(context.Cancellation)))
            .Add<Reader>();

        if (outerIsStage) {
            using var outer = chain.CreateStage(world);
            outer.Tick();
        }
        else {
            var scheduler = world.AcquireAddon<Scheduler>();
            scheduler.ConfigureSchedule(Label, s => s with { Chain = chain });
            scheduler.Tick();
        }

        Assert.Equal(["queue", "read 0"], probe.Calls);
        probe.AssertCommitted(world);
    }

    [Fact]
    public void WorldExecute_IsImmediateWhileQueuedWritesStayPending()
    {
        using var world = new World();
        var probe = world.AcquireAddon<Probe>();
        using var stage = SystemChain.Empty
            .Add<Writer>()
            .Add(() => new Callback(context => context.World.Execute(probe.Target, new Write(2))))
            .Add<Reader>()
            .CreateStage(world);

        stage.Tick();

        Assert.Equal(["queue", "read 2"], probe.Calls);
        probe.AssertCommitted(world);
    }

    private sealed class TickThenThrow(SystemStage inner, Exception error) : ICommand
    {
        public void Execute(World world, Entity target)
        {
            inner.Tick();
            throw error;
        }
    }

    [Fact]
    public void FailedApply_NestedTickCannotConsumeCommandsBeforeTheOuterCommandReturns()
    {
        using var world = new World();
        var probe = world.AcquireAddon<Probe>();
        using var inner = SystemChain.Empty.Add<Writer>().CreateStage(world);
        using var outer = SystemChain.Empty.CreateStage(world);
        var error = new InvalidOperationException("after nested tick");
        world.Commands.Enqueue(CommandRequest.Create(probe.Target, new TickThenThrow(inner, error)));

        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => outer.Tick()));
        Assert.Equal(["queue"], probe.Calls);
        Assert.Equal(0, probe.Target.Get<int>());
        Assert.Equal(1, world.Commands.Count);

        outer.Tick();
        probe.AssertCommitted(world);
    }

    [Fact]
    public void ConcurrentTick_RejectsTheOtherThreadAndAllowsItAfterTheOuterTick()
    {
        using var world = new World();
        var probe = world.AcquireAddon<Probe>();
        var scheduler = world.AcquireAddon<Scheduler>();
        using var outer = SystemChain.Empty.Add<Writer>().Add(() => new Callback(_ => {
            Assert.IsType<InvalidOperationException>(TickOnWorker());
            Assert.Equal(0, probe.Target.Get<int>());
            Assert.Equal(1, world.Commands.Count);
        })).CreateStage(world);

        outer.Tick();
        probe.AssertCommitted(world);
        world.Commands.Enqueue(CommandRequest.Create(probe.Target, new Write(2)));
        Assert.Null(TickOnWorker());
        Assert.Equal(2, probe.Target.Get<int>());
        Assert.Equal(0, world.Commands.Count);

        Exception? TickOnWorker()
        {
            Exception? failure = null;
            var worker = new Thread(() => {
                failure = Xunit.Record.Exception(() => scheduler.Tick());
            }) { IsBackground = true };
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
            return failure;
        }
    }
}
