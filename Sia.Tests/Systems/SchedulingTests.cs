namespace Sia.Tests.Systems;

public class SchedulingTests
{
    private sealed class InitSystem(string name, List<string> calls) : SystemBase
    {
        public override void Initialize(World world) => calls.Add(name);
    }

    private sealed class Lease : IAddon;

    private sealed class LeaseOwner : AddonSystemBase
    {
        public override void Initialize(World world) => AddAddon<Lease>(world);
    }

    private sealed class Entry(string name, List<string> calls) : IScheduleEntry
    {
        public void Tick(WorldContext context) => calls.Add(name);
    }

    private sealed class OneShotScheduleSource(Scheduler scheduler, List<string> calls) : IScheduleSource
    {
        private bool _initialized;
        private bool _updateAdded;

        public void OnBeginTick()
        {
            if (_initialized) {
                return;
            }
            _initialized = true;
            scheduler.ConfigureSchedule(
                CoreSchedules.Update,
                static schedule => schedule.After(CoreSchedules.First));
            scheduler.RegisterEntry(CoreSchedules.First, new Entry("first", calls));
        }

        public void OnBeforeSchedule(ScheduleLabel label)
        {
            if (label == CoreSchedules.Update && !_updateAdded) {
                _updateAdded = true;
                scheduler.RegisterEntry(label, new Entry("update", calls));
            }
        }
    }

    [Fact]
    public void Tick_OrdersSchedulesByDependency()
    {
        var calls = new List<string>();
        using var world = new World();
        var scheduler = world.AddAddon(static () => new Scheduler())
            .ConfigureSchedule(CoreSchedules.Update, schedule =>
                schedule.Add(() => new InitSystem("update", calls)).After(CoreSchedules.Startup))
            .ConfigureSchedule(CoreSchedules.Startup, schedule =>
                schedule.Add(() => new InitSystem("startup", calls)));

        scheduler.Tick();

        Assert.Equal(["startup", "update"], calls);
    }

    [Fact]
    public void Tick_ReleasesEarlierStagesAndRebuildsAfterFactoryFailure()
    {
        using var world = new World();
        var released = new List<Lease>();
        world.OnAddonRemoved += addon => {
            if (addon is Lease lease) released.Add(lease);
        };
        var calls = new List<string>();
        var error = new InvalidOperationException("update factory");
        var fail = true;
        var scheduler = world.AcquireAddon<Scheduler>()
            .ConfigureSchedule(CoreSchedules.First, static schedule => schedule.Add<LeaseOwner>())
            .ConfigureSchedule(CoreSchedules.Update, schedule => schedule
                .After(CoreSchedules.First)
                .Add(() => fail ? throw error : new InitSystem("update", calls)));

        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => scheduler.Tick()));
        var rolledBack = Assert.Single(released);
        Assert.False(world.TryGetAddon<Lease>(out _));
        Assert.Empty(calls);

        fail = false;
        scheduler.Tick();
        var active = world.GetAddon<Lease>();
        Assert.NotSame(rolledBack, active);
        Assert.Equal(["update"], calls);

        scheduler.Tick();
        Assert.Same(active, world.GetAddon<Lease>());
        Assert.Equal(["update"], calls);

        Assert.True(world.RemoveAddon<Scheduler>());
        Assert.Equal([rolledBack, active], released);
        Assert.False(world.TryGetAddon<Lease>(out _));
    }

    [Fact]
    public void Tick_ReportsOnlyTheExactScheduleCycle()
    {
        using var world = new World();
        var upstream = new ScheduleLabel("upstream");
        var first = new ScheduleLabel("cycle.first");
        var second = new ScheduleLabel("cycle.second");
        var scheduler = world.AddAddon(static () => new Scheduler())
            .ConfigureSchedule(upstream, schedule => schedule.Before(first))
            .ConfigureSchedule(first, schedule => schedule.Before(second))
            .ConfigureSchedule(second, schedule => schedule.Before(first));

        var exception = Assert.Throws<ScheduleCycleException>(() => scheduler.Tick());

        Assert.Equal([first, second, first], exception.Cycle.ToArray());
        Assert.DoesNotContain(upstream, exception.Cycle);
    }

    [Fact]
    public void Tick_AppliesSourceContributionsBeforeTheFirstPlan()
    {
        var calls = new List<string>();
        using var world = new World();
        var scheduler = world.AddAddon(static () => new Scheduler());
        using var source = scheduler.RegisterSource(new OneShotScheduleSource(scheduler, calls));

        scheduler.Tick();

        Assert.Equal(["first", "update"], calls);
    }

    [Fact]
    public void Tick_ReplansChangesAndSkipsManualSchedulesUntilRequested()
    {
        var calls = new List<string>();
        using var world = new World();
        var manual = new ScheduleLabel("manual");
        var scheduler = world.AddAddon(static () => new Scheduler());
        using var first = scheduler.RegisterEntry(
            CoreSchedules.First, new Entry("first", calls));
        using var update = scheduler.RegisterEntry(
            CoreSchedules.Update, new Entry("update", calls));
        using var manualEntry = scheduler.RegisterEntry(
            manual, new Entry("manual", calls));
        scheduler.ConfigureSchedule(manual, static schedule => schedule.AsManual());

        scheduler.Tick();
        scheduler.ConfigureSchedule(
            CoreSchedules.First,
            static schedule => schedule.After(CoreSchedules.Update));
        scheduler.Tick();
        scheduler.TickSchedule(manual);

        Assert.Equal(
            ["first", "update", "update", "first", "manual"],
            calls);
    }
}
