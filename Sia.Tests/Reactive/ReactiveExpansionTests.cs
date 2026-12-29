using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class ReactiveExpansionTests
{
    [Fact]
    public void DeeplyNestedComponents_MountAndUnmountOnASmallStack()
    {
        const int depth = 100_000;
        RunOnDedicatedStack(256 * 1024, () => {
            using var world = new World();
            var mount = world.Mount(RenderNested, new DeepNestProps(0, depth));

            var leaf = world.FindSingle<DeepNestValue>();
            Assert.Equal(depth, leaf.Get<DeepNestValue>().Value);

            mount.Unmount();
            Assert.Equal(0, world.Count);
        });
    }

    [Fact]
    public void ForEachOfModeratelyDeepItems_TearsDownWithoutRecursing()
    {
        const int itemDepth = 60;
        const int itemCount = 25;
        using var world = new World();

        var mount = world.Mount(
            (in Unit _, ref Hooks _) => ForEach<int, ComponentTerm<DeepNestProps>>(
                [..Enumerable.Range(0, itemCount)
                    .Select(i => (i, Component(RenderNested, new DeepNestProps(0, itemDepth))))]),
            default(Unit));

        Assert.Equal(itemCount, world.FindAll<DeepNestValue>().Length);

        mount.Unmount();
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void ForEach_WithManyShallowSiblings_MountsAndUnmountsCleanly()
    {
        const int itemCount = 1000;
        using var world = new World();

        var mount = world.Mount(
            (in Unit _, ref Hooks _) => ForEach<int, DeepNestValue, EntityTerm<HList<DeepNestValue, EmptyHList>, UnitTerm>>(
                static (in DeepNestValue item) => Entity(HList.From(item)),
                [..Enumerable.Range(0, itemCount).Select(i => (i, new DeepNestValue(i)))]),
            default(Unit));

        Assert.Equal(itemCount, world.FindAll<DeepNestValue>().Length);

        mount.Unmount();
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void NestedComponentSiblings_ExpandInPreOrderDepthFirstSequence()
    {
        var calls = new List<string>();
        using var world = new World();
        ReactiveComponent<LeafName> leaf = (in LeafName name, ref Hooks _)
            => new ReactiveNode<EffectTerm<OrderLogEffect>>(
                Term.Effect(new OrderLogEffect(calls, name.Value)));

        var mount = world.Mount(
            (in Unit _, ref Hooks _) => Group(
                Component(
                    (in Unit _, ref Hooks _) => Group(
                        Component(leaf, new LeafName("X1")),
                        Component(leaf, new LeafName("X2"))),
                    default(Unit)),
                Component(leaf, new LeafName("Y"))),
            default(Unit));

        Assert.Equal(["X1", "X2", "Y"], calls);

        mount.Unmount();
    }

    [Fact]
    public void FailedChildExpansion_PreservesTheParentAndRetriesOnItsNextRender()
    {
        using var world = new World();
        var probe = new FlakyChildProbe();
        var mount = world.Mount(
            (in Unit _, ref Hooks hooks) => {
                var reveal = hooks.UseState(false);
                var unrelated = hooks.UseState(0);
                return Entity(
                    HList.From(new BoundaryMarker(), new UnrelatedCounter(unrelated.Value)),
                    Group(
                        On(
                            reveal,
                            static (in RevealEvent _, in State<bool> state) => state.Set(true)),
                        On(
                            unrelated,
                            static (in BumpUnrelatedEvent _, in State<int> state) =>
                                state.Set(state.Value + 1)),
                        When(
                            reveal.Value,
                            new ReactiveNode<LiftTerm<FlakyChildSpec>>(
                                Term.Lift(new FlakyChildSpec(probe))))));
            },
            default(Unit));

        var marker = world.FindSingle<BoundaryMarker>();

        world.Send(marker, new RevealEvent());
        var error = Assert.Throws<InvalidOperationException>(world.FlushReactive);
        Assert.Equal("flaky child failed", error.Message);

        Assert.Empty(world.FindAll<FlakyChildMarker>());
        Assert.True(mount.IsMounted);
        Assert.Equal(marker, world.FindSingle<BoundaryMarker>());
        Assert.Equal(0, probe.MountCount);

        probe.ShouldThrow = false;
        world.Send(marker, new BumpUnrelatedEvent());
        world.FlushReactive();

        Assert.Equal(1, marker.Get<UnrelatedCounter>().Value);
        Assert.Equal(1, probe.MountCount);
        Assert.Single(world.FindAll<FlakyChildMarker>());

        mount.Unmount();
        Assert.Equal(0, world.Count);
    }

    private static ReactiveNode RenderNested(in DeepNestProps props, ref Hooks _)
        => props.Level >= props.Depth
            ? Entity(HList.From(new DeepNestValue(props.Level)))
            : Component(RenderNested, new DeepNestProps(props.Level + 1, props.Depth));

    private static void RunOnDedicatedStack(int stackSizeBytes, Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() => {
            try {
                body();
            }
            catch (Exception error) {
                failure = error;
            }
        }, stackSizeBytes);
        thread.Start();
        thread.Join();

        if (failure != null) {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }
}

public readonly record struct BoundaryMarker;
public readonly record struct RevealEvent : IEvent;
public readonly record struct BumpUnrelatedEvent : IEvent;
public readonly record struct UnrelatedCounter(int Value);

public sealed class FlakyChildProbe
{
    public bool ShouldThrow = true;
    public int MountCount;
}

public readonly record struct FlakyChildMarker;

public readonly record struct FlakyChildSpec(FlakyChildProbe Probe)
    : ISpec<FlakyChildSpec, Unit, EntityTerm<HList<FlakyChildMarker, EmptyHList>, UnitTerm>>
{
    public static EntityTerm<HList<FlakyChildMarker, EmptyHList>, UnitTerm> Expand(
        in FlakyChildSpec props, in Unit state, in ExpandContext context)
    {
        if (props.Probe.ShouldThrow) {
            throw new InvalidOperationException("flaky child failed");
        }
        props.Probe.MountCount++;
        return Term.Entity(HList.From(new FlakyChildMarker()));
    }
}

public readonly record struct LeafName(string Value);

public readonly record struct OrderLogEffect(List<string> Calls, string Name) : IEffect<OrderLogEffect>
{
    public static void Mount(in OrderLogEffect self) => self.Calls.Add(self.Name);
    public static void Reconcile(in OrderLogEffect previous, in OrderLogEffect next) {}
    public static void Unmount(in OrderLogEffect self) {}
}

public readonly record struct DeepNestProps(int Level, int Depth);
public readonly record struct DeepNestValue(int Value);
