namespace Sia.Tests.Systems;

public class PlannerTests
{
    private sealed class FirstSystem : SystemBase;
    private sealed class SecondSystem : SystemBase;
    private sealed class AfterSetSystem : SystemBase;

    [SiaSystem]
    [SiaBefore<GeneratedSecondSystem>]
    public class GeneratedFirstSystem : SystemBase;

    [SiaSystem]
    public class GeneratedSecondSystem : SystemBase;

    public readonly struct SimulationSet : ISystemSet;
    public readonly struct PresentationSet : ISystemSet;

    [SiaSystem]
    public class InputBridgeSystem(List<string> calls) : SystemBase(Matchers.Any)
    {
        public override void Execute(WorldContext context, IEntityQuery query)
            => calls.Add(nameof(InputBridgeSystem));
    }

    [SiaSystem]
    [SiaInSet<SimulationSet>]
    [SiaAfter<InputBridgeSystem>]
    public class PhysicsSystem(List<string> calls) : SystemBase(Matchers.Any)
    {
        public override void Execute(WorldContext context, IEntityQuery query)
            => calls.Add(nameof(PhysicsSystem));
    }

    [SiaSystem]
    [SiaInSet<PresentationSet>]
    [SiaAfterSet<SimulationSet>]
    public class RenderPrepSystem(List<string> calls) : SystemBase(Matchers.Any)
    {
        public override void Execute(WorldContext context, IEntityQuery query)
            => calls.Add(nameof(RenderPrepSystem));
    }

    private sealed class NamedSystem(string name, List<string> calls) : SystemBase
    {
        public override void Initialize(World world) => calls.Add(name);
    }

    [Fact]
    public void Plan_OrdersByTypeAndSetWithoutMutatingTheOriginalSchedule()
    {
        var original = new Schedule(CoreSchedules.Update);
        var configured = original.Add<AfterSetSystem>().Before(CoreSchedules.Last);

        Assert.Empty(original.Chain.Entries);
        Assert.Empty(original.RunsBefore);
        Assert.Single(configured.Chain.Entries);
        Assert.Contains(CoreSchedules.Last, configured.RunsBefore);

        var set = new SystemSetLabel("ordered");
        var plan = configured.Chain
            .Add<SecondSystem>()
            .Add<FirstSystem>()
            .Configure<FirstSystem>(descriptor => descriptor.InSet(set).Before<SecondSystem>())
            .Configure<SecondSystem>(descriptor => descriptor.InSet(set))
            .Configure<AfterSetSystem>(descriptor => descriptor.After(set))
            .Plan();

        Assert.Equal([typeof(FirstSystem), typeof(SecondSystem), typeof(AfterSetSystem)],
            plan.Entries.Select(entry => entry.Id.Type));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(1025)] // The last system makes a slot in the first 32 × 32 group ready again.
    public void CreateStage_InstantiatesLazyFactoriesInStablePlanOrder(int count)
    {
        using var world = new World();
        var calls = new List<string>();
        var creations = 0;
        var ids = Enumerable.Range(0, count).Select(i => SystemId.Func($"system-{i}")).ToArray();
        var chain = SystemChain.Empty;
        foreach (var id in ids) {
            chain = chain.Add(id, () => Create(id));
        }
        chain = chain.Configure(ids[1], descriptor => descriptor.After(ids[^1]));

        var expected = ids.Where(id => id != ids[1]).Append(ids[1]);
        Assert.Equal(expected, chain.Plan().Entries.Select(entry => entry.Id));
        Assert.Equal(0, creations);

        using var stage = chain.CreateStage(world);
        Assert.Equal(count, creations);
        Assert.Equal(expected.Select(id => id.Name), calls);

        ISystem Create(SystemId id)
        {
            creations++;
            return new NamedSystem(id.Name, calls);
        }
    }

    [Fact]
    public void Plan_ExcludesUpstreamSystemsFromCycleReports()
    {
        var upstream = SystemId.Func("upstream");
        var first = SystemId.Func("cycle.first");
        var second = SystemId.Func("cycle.second");
        var chain = SystemChain.Empty
            .Add(upstream, static () => new FirstSystem())
            .Add(first, static () => new FirstSystem())
            .Add(second, static () => new FirstSystem())
            .Configure(upstream, descriptor => descriptor.Before(first))
            .Configure(first, descriptor => descriptor.Before(second))
            .Configure(second, descriptor => descriptor.Before(first));

        var exception = Assert.Throws<SystemCycleException>(() => chain.Plan());

        Assert.Equal([first, second, first], exception.Cycle.ToArray());
        Assert.DoesNotContain(upstream, exception.Cycle);
    }

    [Fact]
    public void Plan_DistinguishesGeneratedTypesFromSameNamedFunctions()
    {
        var first = SystemId.For<GeneratedFirstSystem>();
        var runtimeId = SystemId.ForType(typeof(GeneratedFirstSystem));
        var function = SystemId.Func(typeof(GeneratedFirstSystem).FullName!);

        Assert.Equal(first, runtimeId);
        Assert.Equal(first.GetHashCode(), runtimeId.GetHashCode());
        Assert.NotEqual(first, function);

        var plan = SystemChain.Empty
            .Add<GeneratedSecondSystem>()
            .Add(function, static () => new FirstSystem())
            .Add<GeneratedFirstSystem>()
            .Plan();

        Assert.Equal([function, first, SystemId.For<GeneratedSecondSystem>()], plan.Entries.Select(entry => entry.Id));
    }

    [Fact]
    public void Tick_ExecutesGeneratedSetsAndNamedFunctionsInDependencyOrder()
    {
        var calls = new List<string>();
        using var world = new World();
        var collectInput = SystemId.Func("collect-input");
        var commitInput = SystemId.Func("commit-input");
        var telemetry = SystemId.Func("telemetry");

        using var stage = SystemChain.Empty
            .Add(() => new RenderPrepSystem(calls))
            .Add(commitInput, () => new FSystem((_, _, _, _) => calls.Add(nameof(commitInput)), Matchers.Any))
            .Add(() => new PhysicsSystem(calls))
            .Add(telemetry, () => new FSystem((_, _, _, _) => calls.Add(nameof(telemetry)), Matchers.Any))
            .Add(collectInput, () => new FSystem((_, _, _, _) => calls.Add(nameof(collectInput)), Matchers.Any))
            .Add(() => new InputBridgeSystem(calls))
            .Configure(commitInput, descriptor => descriptor
                .After(collectInput)
                .Before<InputBridgeSystem>())
            .Configure(telemetry, descriptor => descriptor
                .AfterSet<PresentationSet>())
            .CreateStage(world);

        stage.Tick();

        Assert.Equal(
            [
                nameof(collectInput),
                nameof(commitInput),
                nameof(InputBridgeSystem),
                nameof(PhysicsSystem),
                nameof(RenderPrepSystem),
                nameof(telemetry)
            ],
            calls);
    }
}
