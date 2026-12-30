namespace Sia.Tests.Systems;

public partial class SystemBaseTests
{
    public partial record struct VariableData([Sia] int Value);
    public partial record struct ConstData([Sia] int Value);

    private sealed class RecordValues() : SystemBase(Matchers.Of<VariableData>())
    {
        public int[] Values { get; private set; } = [];

        public override void Execute(WorldContext context, IEntityQuery query)
        {
            Values = new int[query.Count];
            query.RecordSlices(Values, static (ref VariableData data, out int value) => value = data.Value);
        }
    }

    private sealed class Increment() : SystemBase(Matchers.Of<VariableData>())
    {
        public override void Execute(WorldContext context, IEntityQuery query)
        {
            query.ForSlice(static (ref VariableData data) => data.Value++);
            query.ForSliceOnParallel(static (ref VariableData data) => data.Value++);
        }
    }

    private sealed class AddConstant() : SystemBase(Matchers.Of<VariableData, ConstData>())
    {
        public override void Execute(WorldContext context, IEntityQuery query)
        {
            query.ForSlice(static (ref VariableData data, ref ConstData delta) => data.Value += delta.Value);
            query.ForSliceOnParallel(static (ref VariableData data, ref ConstData delta) => data.Value += delta.Value);
        }
    }

    private sealed class ParallelIncrement : ParallelSystemBase<VariableData>
    {
        protected override void HandleSlice(in WorldContext context, ref VariableData data) => data.Value++;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Tick_MakesSequentialAndParallelWritesVisibleToChildren(bool padding, bool withConstant)
    {
        using var fixture = new WorldFixture();
        var child = new RecordValues();
        var children = SystemChain.Empty.Add(() => child);
        SystemChain updates;
        if (withConstant) {
            fixture.Prepare(new VariableData(), new ConstData(1), 100, padding);
            updates = SystemChain.Empty.Add(() => new AddConstant { Children = children });
        }
        else {
            fixture.Prepare(new VariableData(), 100, padding);
            updates = SystemChain.Empty.Add(() => new Increment { Children = children });
        }

        using var stage = updates.CreateStage(fixture.World);
        stage.Tick();

        Assert.Equal(Enumerable.Repeat(2, 100), child.Values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tick_FinishesParallelWritesBeforeTheNextSystemReads(bool padding)
    {
        using var fixture = new WorldFixture();
        fixture.Prepare(new VariableData(), 100, padding);
        var next = new RecordValues();
        using var stage = SystemChain.Empty
            .Add<ParallelIncrement>()
            .Add(() => next)
            .CreateStage(fixture.World);

        stage.Tick();

        Assert.Equal(Enumerable.Repeat(1, 100), next.Values);
    }

    [Fact]
    public void Tick_ProcessesTriggeredChangesOnceAndSkipsUnchangedEntities()
    {
        using var world = new World();
        var target = world.Create(HList.From(new VariableData(), new ConstData()));
        var unchanged = world.Create(HList.From(new VariableData(7), new ConstData(3)));
        using var stage = SystemChain.Empty
            .Add(() => new AddConstant { Trigger = EventUnion.Of<ConstData.SetValue>() })
            .CreateStage(world);

        target.Execute(new ConstData.SetValue(1));
        stage.Tick();
        Assert.Equal(2, new VariableData.View(target).Value);

        stage.Tick();
        Assert.Equal(2, new VariableData.View(target).Value);
        Assert.Equal(7, new VariableData.View(unchanged).Value);
    }
}
