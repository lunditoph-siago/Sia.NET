namespace Sia.Tests.Systems;

public sealed class ScheduleReorderTests
{
    private sealed class Counter(string name, List<string> calls) : SystemBase(Matchers.Any)
    {
        private int _ticks;

        public override void Initialize(World world) => calls.Add($"+{name}");
        public override void Uninitialize(World world) => calls.Add($"-{name}");
        public override void Execute(WorldContext context, IEntityQuery query)
            => calls.Add($"{name}{++_ticks}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReorderingSchedules_PreservesBindingsAndInstanceState(bool useBefore)
    {
        using var world = new World();
        var scheduler = world.AcquireAddon<Scheduler>();
        var a = new ScheduleLabel("A");
        var b = new ScheduleLabel("B");
        var calls = new List<string>();
        scheduler.ConfigureSchedule(a, s => s.Add(() => new Counter("A", calls)));
        scheduler.ConfigureSchedule(b, s => s.Add(() => new Counter("B", calls)));
        scheduler.Tick();
        Assert.Equal(["+A", "+B", "A1", "B1"], calls);
        calls.Clear();

        if (useBefore) scheduler.ConfigureSchedule(b, s => s.Before(a));
        else scheduler.ConfigureSchedule(a, s => s.After(b));
        scheduler.Tick();

        Assert.Equal(["B2", "A2"], calls);
    }

    [Fact]
    public void ReplacingChainWithSameSystemType_UsesNewFactory()
    {
        using var world = new World();
        var scheduler = world.AcquireAddon<Scheduler>();
        var label = new ScheduleLabel("A");
        var calls = new List<string>();
        scheduler.ConfigureSchedule(label, s => s.Add(() => new Counter("old", calls)));
        scheduler.Tick();
        calls.Clear();

        scheduler.AddSchedule(new Schedule(label).Add(() => new Counter("new", calls)));
        scheduler.TickSchedule(label);

        Assert.Equal(["-old", "+new", "new1"], calls);
    }

    [Fact]
    public void SwitchingToManual_RebindsAndRunsOnlyOnExplicitTick()
    {
        using var world = new World();
        var scheduler = world.AcquireAddon<Scheduler>();
        var label = new ScheduleLabel("A");
        var calls = new List<string>();
        scheduler.ConfigureSchedule(label, s => s.Add(() => new Counter("A", calls)));
        scheduler.Tick();
        calls.Clear();

        scheduler.ConfigureSchedule(label, s => s.AsManual());
        scheduler.Tick();
        Assert.DoesNotContain("A1", calls);
        scheduler.TickSchedule(label);

        Assert.Equal(["-A", "+A", "A1"], calls);
    }
}
