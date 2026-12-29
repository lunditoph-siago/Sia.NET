using Sia.Reactive;

using static Sia.Reactive.Reactive;

using ScopedList = Sia.HList<Sia.Tests.Reactive.ScopedValue, Sia.EmptyHList>;

namespace Sia.Tests.Reactive;

public class ReactiveContextTests
{
    [Fact]
    public void Scope_InvalidatesConsumersAndUnsubscribesThemOnUnmount()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var probe = new ScopeProbe();
        var mount = reconciler.Mount(new ScopeSpec(probe));
        var output = world.FindSingle<ScopedValue>();

        probe.Theme.Set(new Theme(2));
        reconciler.Flush();

        Assert.Equal(output, world.FindSingle<ScopedValue>());
        Assert.Equal(2, output.Get<ScopedValue>().Theme);
        Assert.Equal(2, probe.ConsumerExpansions);

        probe.Visible.Set(false);
        reconciler.Flush();
        Assert.Empty(world.FindAll<ScopedValue>());

        probe.Theme.Set(new Theme(3));
        reconciler.Flush();
        Assert.Equal(2, probe.ConsumerExpansions);
        Assert.Empty(world.FindAll<ScopedValue>());

        mount.Unmount();
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void NestedProviders_PropagateChangesOnlyToTheirOwnConsumers()
    {
        using var world = new World();
        var mount = world.Mount(
            static (in Unit _, ref Hooks hooks) => {
                var outer = hooks.UseState(1);
                var inner = hooks.UseState(2);
                var shadow = Use<Theme, EntityTerm<HList<ShadowValue, EmptyHList>, UnitTerm>>(
                    static (in Theme theme) => Entity(HList.From(new ShadowValue(theme.Value))));
                return Entity(
                    HList.From(new ParentMarker()),
                    Group(
                        On(outer, static (in SetOuter message, in State<int> state) => state.Set(message.Value)),
                        On(inner, static (in SetInner message, in State<int> state) => state.Set(message.Value)),
                        Provide(new Theme(outer.Value), Group(
                            Component(RenderChild, default(Unit)),
                            Provide(new Theme(inner.Value), shadow)))));
            },
            default(Unit));
        var parent = world.FindSingle<ParentMarker>();
        AssertThemes(1, 2);

        world.Send(parent, new SetInner(20));
        world.FlushReactive();
        AssertThemes(1, 20);

        world.Send(parent, new SetOuter(999));
        world.FlushReactive();
        AssertThemes(999, 20);

        world.Send(parent, new SetOuter(7));
        world.FlushReactive();
        AssertThemes(7, 20);

        world.Send(parent, new SetOuter(9));
        world.Send(parent, new SetOuter(11));
        world.FlushReactive();
        AssertThemes(11, 20);

        mount.Unmount();
        Assert.Equal(0, world.Count);

        static ReactiveNode RenderChild(in Unit _, ref Hooks hooks)
            => Use<Theme, EntityTerm<ScopedList, UnitTerm>>(
                static (in Theme theme) => Entity(HList.From(new ScopedValue(theme.Value))));

        void AssertThemes(int outer, int inner)
        {
            Assert.Equal(outer, world.FindSingle<ScopedValue>().Get<ScopedValue>().Theme);
            Assert.Equal(inner, world.FindSingle<ShadowValue>().Get<ShadowValue>().Value);
        }
    }

    [Fact]
    public void ExpandContextUseState_AddingFirstHookAfterInitialRender_IsRejected()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var mount = reconciler.Mount(new ConditionalStateSpec(false));

        mount.Update(new ConditionalStateSpec(true));

        var error = Assert.Throws<InvalidOperationException>(reconciler.Flush);
        Assert.Contains("Hook count changed", error.Message);

        mount.Unmount();
    }
}

public readonly record struct Theme(int Value);
public readonly record struct ScopedValue(int Theme);

public readonly record struct ConditionalStateSpec(bool Enabled)
    : ISpec<ConditionalStateSpec, Unit, UnitTerm>
{
    public static UnitTerm Expand(
        in ConditionalStateSpec props,
        in Unit state,
        in ExpandContext context)
    {
        if (props.Enabled) {
            _ = context.UseState(0);
        }
        return default;
    }
}

public sealed class ScopeProbe
{
    public StateRef<Theme> Theme;
    public State<bool> Visible;
    public int ConsumerExpansions;
}

public readonly record struct ScopeSpec(ScopeProbe Probe)
    : ISpec<ScopeSpec, Theme,
        ScopeTerm<Theme, CondTerm<LiftTerm<ScopeConsumerSpec>>>>
{
    public static Theme InitialState(in ScopeSpec props) => new(1);

    public static ScopeTerm<Theme, CondTerm<LiftTerm<ScopeConsumerSpec>>> Expand(
        in ScopeSpec props,
        in Theme state,
        in ExpandContext context)
    {
        props.Probe.Theme = context.UseState<Theme>();
        props.Probe.Visible = context.UseState(true);
        return Term.Scope(
            state,
            Term.Cond(
                props.Probe.Visible.Value,
                Term.Lift(new ScopeConsumerSpec(props.Probe))));
    }
}

public readonly record struct ScopeConsumerSpec(ScopeProbe Probe)
    : ISpec<ScopeConsumerSpec, int, EntityTerm<ScopedList, UnitTerm>>
{
    public static EntityTerm<ScopedList, UnitTerm> Expand(
        in ScopeConsumerSpec props,
        in int state,
        in ExpandContext context)
    {
        props.Probe.ConsumerExpansions++;
        return Term.Entity(HList.From(
            new ScopedValue(context.Use<Theme>().Value)));
    }
}

public readonly record struct ShadowValue(int Value);
public readonly record struct SetOuter(int Value) : IEvent;
public readonly record struct SetInner(int Value) : IEvent;
