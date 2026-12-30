using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class ReactiveSchedulingTests
{
    private readonly record struct TestSchedule;
    private record struct TickCounter(int First, int Second);

    private sealed class IncrementSystem() : SystemBase(Matchers.Of<TickCounter>())
    {
        public override void Execute(WorldContext context, IEntityQuery query)
            => query.ForSlice(static (ref TickCounter counter) => counter.First++);
    }

    private sealed class SecondSystem() : SystemBase(Matchers.Of<TickCounter>())
    {
        public override void Execute(WorldContext context, IEntityQuery query)
            => query.ForSlice(static (ref TickCounter counter) => counter.Second++);
    }

    private sealed class FailingSystem : SystemBase
    {
        public override void Initialize(World world)
            => throw new InvalidOperationException("system failed");
    }

    [SiaSystem]
    [SiaBefore<CyclicSecondSystem>]
    public sealed class CyclicFirstSystem : SystemBase
    {
        public static int InitializeCount;

        public override void Initialize(World world) => InitializeCount++;
    }

    [SiaSystem]
    [SiaBefore<CyclicFirstSystem>]
    public sealed class CyclicSecondSystem : SystemBase
    {
        public static int InitializeCount;

        public override void Initialize(World world) => InitializeCount++;
    }

    private readonly record struct ScheduledSpec
        : ISpec<ScheduledSpec, int, ScheduleTerm<TestSchedule, SystemTerm<IncrementSystem>>>
    {
        public static ScheduleTerm<TestSchedule, SystemTerm<IncrementSystem>> Expand(
            in ScheduledSpec props,
            in int state,
            in ExpandContext context)
            => Term.Schedule(new TestSchedule(), Term.System<IncrementSystem>());
    }

    [Fact]
    public void ScheduleTerm_RegistersExecutesAndDetachesItsSystems()
    {
        using var world = new World();
        var counter = world.Create(HList.From(new TickCounter()));
        var reconciler = world.AcquireAddon<Reconciler>();
        var scheduler = world.GetAddon<Scheduler>();
        var mount = reconciler.Mount(new ScheduledSpec());
        var registry = Assert.Single(reconciler.GetSchedules<TestSchedule>());

        scheduler.TickSchedule(registry.Label);

        Assert.Equal(1, counter.Get<TickCounter>().First);
        Assert.Single(registry.CurrentPlan!.Entries);

        mount.Unmount();
        scheduler.TickSchedule(registry.Label);

        Assert.Equal(1, counter.Get<TickCounter>().First);
        Assert.Empty(reconciler.GetSchedules<TestSchedule>());
    }

    [Fact]
    public void SharedSchedule_TicksBothRootsUntilEachIsUnmounted()
    {
        using var world = new World();
        var counter = world.Create(HList.From(new TickCounter()));
        var scheduler = world.AcquireAddon<Scheduler>();
        var label = ScheduleLabel.For<TestSchedule>();
        var first = world.Mount(
            static (in Unit _, ref Hooks _) => Schedule(default(TestSchedule), System<IncrementSystem>()),
            default(Unit));
        var second = world.Mount(
            static (in Unit _, ref Hooks _) => Schedule(default(TestSchedule), System<SecondSystem>()),
            default(Unit));

        scheduler.TickSchedule(label);
        Assert.Equal(new TickCounter(1, 1), counter.Get<TickCounter>());

        first.Unmount();
        scheduler.TickSchedule(label);
        Assert.Equal(new TickCounter(1, 2), counter.Get<TickCounter>());

        second.Unmount();
        scheduler.TickSchedule(label);
        Assert.Equal(new TickCounter(1, 2), counter.Get<TickCounter>());
    }

    [Fact]
    public void NestedMount_DetachesFailedSchedulesAndFinishesTheOtherRoots()
    {
        using var world = new World();
        var counter = world.Create(HList.From(new TickCounter()));
        var reconciler = world.AcquireAddon<Reconciler>();
        ReactiveMount<Unit> healthy = default;
        var failures = new List<ReactiveMount<Unit>>();
        var outer = world.Mount(
            (in bool start, ref Hooks _) => {
                if (start) {
                    healthy = world.Mount(
                        static (in Unit _, ref Hooks _) =>
                            Schedule(default(TestSchedule), System<IncrementSystem>()), default(Unit));
                    for (var i = 0; i < 2; i++) {
                        failures.Add(world.Mount(
                            static (in Unit _, ref Hooks _) =>
                                Schedule(default(TestSchedule), System<FailingSystem>()), default(Unit)));
                    }
                }
                return None;
            }, false);

        outer.Update(true);
        for (var remaining = 1; remaining >= 0; remaining--) {
            var failure = Assert.Throws<InvalidOperationException>(world.FlushReactive);
            Assert.Equal("system failed", failure.Message);
            Assert.Equal(remaining, failures.Count(static root => root.IsMounted));
        }
        world.FlushReactive();
        Assert.True(outer.IsMounted);
        Assert.True(healthy.IsMounted);
        var registry = Assert.Single(reconciler.GetSchedules<TestSchedule>());
        world.GetAddon<Scheduler>().TickSchedule(registry.Label);
        Assert.Equal(1, counter.Get<TickCounter>().First);
        healthy.Unmount();
        outer.Unmount();
        Assert.Empty(reconciler.GetSchedules<TestSchedule>());
    }

    [Fact]
    public void TickSchedule_FlushesReactiveStateBeforeEntry()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var scheduler = world.GetAddon<Scheduler>();
        var probe = new LifecycleProbe();
        reconciler.Mount(new LifecycleSpec(probe));
        probe.State.Set(7);

        scheduler.TickSchedule(new("unregistered"));

        var output = world.FindSingle<ReactiveValue>();
        Assert.Equal(7, output.Get<ReactiveValue>().Value);
    }

    [Fact]
    public void FlushReactive_RetriesFailedPlansUntilTheCycleIsRemoved()
    {
        using var world = new World();
        world.AcquireAddon<Reconciler>();
        CyclicFirstSystem.InitializeCount = 0;
        CyclicSecondSystem.InitializeCount = 0;
        var mount = world.Mount(
            (in bool includeCycle, ref Hooks _) => Schedule(
                default(TestSchedule),
                Group(
                    System<CyclicFirstSystem>(),
                    When(
                        includeCycle,
                        System<CyclicSecondSystem>()))),
            false);

        Assert.Equal(1, CyclicFirstSystem.InitializeCount);
        Assert.Equal(0, CyclicSecondSystem.InitializeCount);

        mount.Update(true);
        Assert.Throws<SystemCycleException>(world.FlushReactive);
        Assert.Throws<SystemCycleException>(world.FlushReactive);
        Assert.Equal(0, CyclicSecondSystem.InitializeCount);

        mount.Update(false);
        world.FlushReactive();
        mount.Unmount();
    }
}
