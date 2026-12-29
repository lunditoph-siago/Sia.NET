namespace Sia.Tests.Systems;

public partial record struct Health([Sia] int Value);
public partial record struct Armor([Sia] int Value);
public partial record struct Damage([Sia] int Value);

public class ExtractSystemTests
{
    private sealed class ReadHealth() : ExtractSystemBase(Matchers.Any, extractMatcher: Matchers.Of<Health>())
    {
        public List<int> Seen { get; } = [];

        public override void Execute(WorldContext context, IEntityQuery query, IEntityQuery extract)
        {
            Seen.Clear();
            extract.ForSlice((Entity _, ref Health health) => Seen.Add(health.Value));
        }
    }

    private sealed class ReadDamage() : ExtractSystemBase(Matchers.Any, extractMatcher: Matchers.Of<Damage>())
    {
        public List<int> Seen { get; } = [];

        public override void Execute(WorldContext context, IEntityQuery query, IEntityQuery extract)
        {
            Seen.Clear();
            extract.ForSlice((ref Damage damage) => Seen.Add(damage.Value));
        }
    }

    private readonly record struct HealthSnapshot(int EntityId, int HealthValue);

    private sealed class SnapshotHealth : SnapshotExtractSystem<HealthSnapshot>
    {
        protected override IEntityMatcher ExtractMatcher => Matchers.Of<Health>();
        public HealthSnapshot[] Rendered { get; private set; } = [];
        public int RenderCallCount { get; private set; }

        protected override HealthSnapshot Extract(Entity entity)
            => new(entity.Id.Value, entity.Get<Health>().Value);

        protected override void Render(ReadOnlySpan<HealthSnapshot> data)
        {
            RenderCallCount++;
            Rendered = data.ToArray();
        }
    }

    [Fact]
    public void SubWorldReadsExistingAndNewParentEntitiesAcrossTicks()
    {
        using var parent = new World();
        parent.Create(HList.From(new Health(100)));
        parent.Create(HList.From(new Health(200)));
        parent.Create(HList.From(new Health(300)));
        var sub = parent.AcquireAddon<SubWorldAddon>().SubWorld;
        sub.World.Create(HList.From(new Health(-1)));
        var system = new ReadHealth();
        using var stage = SystemChain.Empty.Add(() => system).CreateStage(sub.World);

        sub.Tick(stage);
        Assert.Equal([100, 200, 300], system.Seen.Order());

        parent.Create(HList.From(new Health(10)));
        parent.Create(HList.From(new Health(20), new Armor(5)));
        parent.Create(HList.From(new Health(30)));
        sub.Tick(stage);
        Assert.Equal([10, 20, 30, 100, 200, 300], system.Seen.Order());
    }

    [Fact]
    public void WithoutParentLiveAndSnapshotQueriesReadTheSameWorldAtDifferentTimes()
    {
        using var world = new World();
        var first = world.Create(HList.From(new Health(42)));
        var live = new ReadHealth();
        var snapshot = new SnapshotHealth();
        using var stage = SystemChain.Empty
            .Add(() => live)
            .Add(() => snapshot)
            .CreateStage(world);

        snapshot.RunExtract();
        Assert.Equal(new HealthSnapshot(first.Id.Value, 42), Assert.Single(snapshot.Data.ToArray()));

        first.Get<Health>().Value = 100;
        var second = world.Create(HList.From(new Health(200)));
        snapshot.RunExtract();
        first.Get<Health>().Value = 999;
        second.Get<Health>().Value = 999;
        stage.Tick();

        Assert.Equal([999, 999], live.Seen);
        Assert.Equal(1, snapshot.RenderCallCount);
        Assert.Equal([100, 200], snapshot.Rendered.Select(item => item.HealthValue).Order());
    }

    [Fact]
    public void SubWorldReadsLiveChangesWhileRenderUsesTheLastSnapshot()
    {
        using var parent = new World();
        var first = parent.Create(HList.From(new Health(100), new Damage(10)));
        var second = parent.Create(HList.From(new Health(200), new Damage(20)));
        var sub = parent.AcquireAddon<SubWorldAddon>().SubWorld;
        var health = new ReadHealth();
        var damage = new ReadDamage();
        using var subStage = SystemChain.Empty
            .Add(() => health)
            .Add(() => damage)
            .CreateStage(sub.World);
        var snapshot = new SnapshotHealth();
        using var renderStage = SystemChain.Empty.Add(() => snapshot).CreateStage(parent);
        using var events = new ExtractChannel<int>(capacity: 2);

        snapshot.RunExtract();
        sub.Tick(subStage);
        Assert.Equal([100, 200], health.Seen.Order());
        Assert.Equal([10, 20], damage.Seen.Order());

        first.Get<Health>().Value += 1000;
        second.Get<Health>().Value += 1000;
        first.Get<Damage>().Value = 20;
        Assert.True(events.TryWrite(1));
        Assert.True(events.TryWrite(2));
        sub.Tick(subStage);
        renderStage.Tick();
        Assert.Equal([1100, 1200], health.Seen.Order());
        Assert.Equal([20, 20], damage.Seen);
        Assert.Equal(1, snapshot.RenderCallCount);
        Assert.Equal([100, 200], snapshot.Rendered.Select(item => item.HealthValue).Order());
        var drained = new List<int>();
        Assert.Equal(2, events.Drain(drained.Add));
        Assert.Equal([1, 2], drained);

        snapshot.RunExtract();
        renderStage.Tick();
        Assert.Equal([1100, 1200], snapshot.Rendered.Select(item => item.HealthValue).Order());
    }
}
