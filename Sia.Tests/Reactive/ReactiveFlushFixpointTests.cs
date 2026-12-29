using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class ReactiveFlushFixpointTests
{
    [Fact]
    public void NestedFlush_DefersNewRootsUntilTheCurrentExpansionFinishes()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        MountHandle<HandleSpec>? inner = null;
        var mount = reconciler.Mount(new NestedFlushSpec(() => {
            inner = reconciler.Mount(new HandleSpec(1));
            reconciler.Flush();
            Assert.Empty(world.FindAll<ReactiveValue>());
        }));

        Assert.NotNull(inner);
        Assert.True(inner.Value.IsMounted);
        Assert.Equal(1, world.FindSingle<ReactiveValue>().Get<ReactiveValue>().Value);
        Assert.Single(world.FindAll<BoundaryMarker>());

        inner.Value.Unmount();
        mount.Unmount();
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void MountingANewRootFromAnEffectSetup_CascadingEffectSettlesWithinTheSameFlush()
    {
        using var world = new World();
        var calls = new List<string>();
        MountHandle<EffectOnMountSpec>? inner = null;
        var mount = world.Mount(
            (in Unit _, ref Hooks hooks) => {
                hooks.UseEffect(
                    default(Unit),
                    (in Unit _) => {
                        var reconciler = world.AcquireAddon<Reconciler>();
                        inner = reconciler.Mount(new EffectOnMountSpec(calls));
                        return default(Unit);
                    },
                    static (in Unit _) => {});
                return None;
            },
            default(Unit));

        Assert.NotNull(inner);
        Assert.True(inner.Value.IsMounted);
        Assert.Equal(["inner setup"], calls);

        world.FlushReactive();
        Assert.Equal(["inner setup"], calls);

        inner.Value.Unmount();
        mount.Unmount();
    }

    [Fact]
    public void UseEffect_CleansUpResourcesWhenSetupUnmountsItsRoot()
    {
        using var world = new World();
        var calls = new List<string>();
        ReactiveMount<int> mount = default;
        mount = world.Mount(
            (in int dependency, ref Hooks hooks) => {
                hooks.UseEffect(
                    dependency,
                    (in int value) => {
                        calls.Add($"setup{value}");
                        if (value == 1) mount.Unmount();
                        return value;
                    },
                    (in int resource) => calls.Add($"cleanup{resource}"));
                return Entity(HList.From(dependency));
            },
            0);

        Assert.Equal(["setup0"], calls);
        Assert.Equal(1, world.Count);

        mount.Update(1);
        world.FlushReactive();

        Assert.Equal(["setup0", "cleanup0", "setup1", "cleanup1"], calls);
        Assert.False(mount.IsMounted);
        Assert.Equal(0, world.Count);

        world.FlushReactive();
        Assert.Equal(4, calls.Count);
    }

    [Fact]
    public void EffectsThatKeepRetriggeringEachOther_FailFastInsteadOfHangingForever()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        reconciler.MaxFlushPasses = 20;

        ReactiveComponent<Unit> component = (in Unit _, ref Hooks hooks) => {
            var ping = hooks.UseState(0);
            hooks.UseEffect(
                ping.Value,
                (in int value) => {
                    ping.Set(value + 1);
                    return value;
                },
                static (in int _) => {});
            return None;
        };

        var error = Assert.Throws<InvalidOperationException>(
            () => world.Mount(component, default(Unit)));
        Assert.Contains("did not settle", error.Message);

        Assert.Equal(0, world.Count);
        var recovery = world.Mount(
            static (in Unit _, ref Hooks _) => None,
            default(Unit));
        Assert.True(recovery.IsMounted);
        recovery.Unmount();
    }
}

public readonly record struct EffectOnMountSpec(List<string> Calls)
    : ISpec<EffectOnMountSpec, Unit, DeferredEffectTerm<Unit, Unit>>
{
    public static DeferredEffectTerm<Unit, Unit> Expand(
        in EffectOnMountSpec props,
        in Unit state,
        in ExpandContext context)
    {
        var calls = props.Calls;
        return new(
            default,
            (in Unit _) => { calls.Add("inner setup"); return default; },
            static (in Unit _) => {});
    }
}

public readonly record struct NestedFlushSpec(Action DuringExpand)
    : ISpec<NestedFlushSpec, Unit, EntityTerm<HList<BoundaryMarker, EmptyHList>, UnitTerm>>
{
    public static EntityTerm<HList<BoundaryMarker, EmptyHList>, UnitTerm> Expand(
        in NestedFlushSpec props,
        in Unit state,
        in ExpandContext context)
    {
        props.DuringExpand();
        return Term.Entity(HList.From(new BoundaryMarker()));
    }
}
