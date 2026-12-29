using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Systems;

public sealed class TickCommandTests
{
    private readonly record struct Pipeline;
    private static readonly ScheduleLabel Label = ScheduleLabel.For<Pipeline>();

    private readonly record struct Increment : ICommand
    {
        public void Execute(World world, Entity target) => target.Get<int>()++;
    }

    private sealed class Writer() : SystemBase(Matchers.Of<int>())
    {
        public override void Execute(WorldContext context, IEntityQuery query)
            => query.ForEach(context.World.Commands, static (in IWorldCommandQueue commands, Entity target)
                => commands.Enqueue(CommandRequest.Create(target, new Increment())));
    }

    private sealed class Callback(Action action) : SystemBase(Matchers.Any)
    {
        public override void Execute(WorldContext context, IEntityQuery query) => action();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ScheduledWriter_CommitsOnlyAfterTheReader(bool reactive, bool tickSchedule)
    {
        using var world = new World();
        var target = world.Create(HList.From(0));
        var scheduler = world.AcquireAddon<Scheduler>();
        if (reactive) {
            world.AcquireAddon<Reconciler>();
            world.Mount(static (in Unit _, ref Hooks _) => Schedule(default(Pipeline), System<Writer>()),
                default(Unit));
        }
        else {
            scheduler.ConfigureSchedule(Label, static schedule => schedule.Add<Writer>());
        }
        int? observed = null;
        scheduler.ConfigureSchedule(Label, schedule => schedule
            .Add(() => new Callback(() => {
                Assert.Equal(1, world.Commands.Count);
                observed = target.Get<int>();
            }))
            .Configure<Callback>(static descriptor => descriptor.After<Writer>()));

        if (tickSchedule) scheduler.TickSchedule(Label);
        else scheduler.Tick();

        Assert.Equal(0, observed);
        Assert.Equal(1, target.Get<int>());
        Assert.Equal(0, world.Commands.Count);
    }

    [Fact]
    public void FailedOuterStage_LeavesOnlyItsOwnWorldPending()
    {
        using var world = new World();
        using var other = new World();
        var target = world.Create(HList.From(0));
        var independent = other.Create(HList.From(0));
        using var inner = SystemChain.Empty.Add<Writer>().CreateStage(world);
        using var separate = SystemChain.Empty.Add<Writer>().CreateStage(other);
        var error = new InvalidOperationException();
        using var outer = SystemChain.Empty.Add(() => new Callback(() => {
            inner.Tick();
            separate.Tick();
            throw error;
        })).CreateStage(world);

        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => outer.Tick()));
        Assert.Equal(1, independent.Get<int>());
        Assert.Equal(0, target.Get<int>());
        Assert.Equal(1, world.Commands.Count);

        world.AcquireAddon<Scheduler>().Tick();
        Assert.Equal(1, target.Get<int>());
        Assert.Equal(0, world.Commands.Count);
    }

    [Fact]
    public void ActorTick_RejectsOutsideExecutionAndDrainsOnTheOwner()
    {
        using var world = new World();
        using var stage = SystemChain.Empty.CreateStage(world);
        var target = world.Create(HList.From(0));
        using var actor = new WorldActor(world);
        try {
            Assert.Throws<InvalidOperationException>(() => stage.Tick());
            Assert.Equal(0, world.Commands.Apply(world));
            world.Commands.Enqueue(CommandRequest.Create(target, new Increment()));
            Assert.Throws<InvalidOperationException>(() => world.Commands.Apply(world));
            Assert.Equal(1, world.Commands.Count);
            actor.PostTick(stage);
        }
        finally {
            actor.Complete();
            actor.Run();
        }
        actor.ThrowIfFailed();
        Assert.Equal(0, world.Commands.Count);
    }

    [Fact]
    public void Apply_AfterDisposalRejectsPendingWorkWithoutConsumingIt()
    {
        var world = new World();
        var target = world.Create(HList.From(0));
        world.Dispose();
        Assert.Equal(0, world.Commands.Apply(world));
        world.Commands.Enqueue(CommandRequest.Create(target, new Increment()));
        Assert.Throws<ObjectDisposedException>(() => world.Commands.Apply(world));
        Assert.Equal(1, world.Commands.Count);
    }

    [Fact]
    public void ScopeCopies_ShareOneCommitAndAllowExplicitApply()
    {
        using var world = new World();
        var target = world.Create(HList.From(0));
        var request = CommandRequest.Create(target, new Increment());
        using var scope = new World.TickScope(world);
        var copy = scope;
        world.Commands.Enqueue(request);
        scope.Commit();
        Assert.Equal(1, target.Get<int>());

        world.Commands.Enqueue(request);
        copy.Commit();
        scope.Commit();
        Assert.Equal(1, target.Get<int>());
        Assert.Equal(1, world.Commands.Apply(world));
        Assert.Equal(2, target.Get<int>());
    }

    [Fact]
    public void ExpiredCopy_CannotCommitOrReleaseTheNextScope()
    {
        using var world = new World();
        var target = world.Create(HList.From(0));
        World.TickScope stale;
        using (var previous = new World.TickScope(world)) {
            stale = previous;
        }
        using var current = new World.TickScope(world);
        world.Commands.Enqueue(CommandRequest.Create(target, new Increment()));
        stale.Commit();
        stale.Dispose();
        using var nested = new World.TickScope(world);
        Assert.Null(nested.Owner);
        Assert.Equal(0, target.Get<int>());
        current.Commit();
        Assert.Equal(1, target.Get<int>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyTick_RespectsTheOuterScopeAndDrainsPendingCommands(bool useScheduler)
    {
        using var world = new World();
        using var stage = SystemChain.Empty.CreateStage(world);
        var scheduler = world.AcquireAddon<Scheduler>();
        var target = world.Create(HList.From(0));
        using (var scope = new World.TickScope(world)) {
            world.Commands.Enqueue(CommandRequest.Create(target, new Increment()));
            Tick();
            Assert.Equal(0, target.Get<int>());
        }

        Tick();
        Assert.Equal(1, target.Get<int>());
        Assert.Equal(0, world.Commands.Count);

        void Tick()
        {
            if (useScheduler) scheduler.TickSchedule(Label);
            else stage.Tick();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConcurrentTick_IsRejectedUntilTheOwnerExits(bool useScheduler)
    {
        using var world = new World();
        using var stage = SystemChain.Empty.CreateStage(world);
        var scheduler = world.AcquireAddon<Scheduler>();
        using (var scope = new World.TickScope(world)) {
            Assert.IsType<InvalidOperationException>(TickOnWorker());
        }
        Assert.Null(TickOnWorker());

        Exception? TickOnWorker()
        {
            Exception? failure = null;
            var worker = new Thread(() => {
                failure = Xunit.Record.Exception(() => {
                    if (useScheduler) scheduler.Tick();
                    else stage.Tick();
                });
            }) { IsBackground = true };
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
            return failure;
        }
    }
}
