using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class ReactiveComponentIntegrationTests
{
    [Fact]
    public void NestedHookComponents_UpdateIndependently()
    {
        using var world = new World();
        var mount = world.Mount(
            static (in ParentProps props, ref Hooks hooks) => {
                var multiplier = hooks.UseState(1);
                return Entity(
                    HList.From(new ParentMarker()),
                    Group(
                        On(
                            multiplier,
                            static (in SetMultiplier message, in State<int> state) =>
                                state.Set(message.Value)),
                        Component(RenderChild, new ChildProps(props.Seed * multiplier.Value))));
            },
            new ParentProps(10));

        var parent = world.FindSingle<ParentMarker>();
        var child = world.FindSingle<ChildValue>();
        Assert.Equal(10, child.Get<ChildValue>().Value);

        world.Send(child, new BumpEvent());
        world.Send(child, new BumpEvent());
        world.FlushReactive();
        Assert.Equal(12, child.Get<ChildValue>().Value);

        world.Send(parent, new SetMultiplier(3));
        world.FlushReactive();
        Assert.Equal(32, child.Get<ChildValue>().Value);

        world.Send(child, new BumpEvent());
        world.FlushReactive();
        Assert.Equal(33, child.Get<ChildValue>().Value);

        mount.Unmount();
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void ForEachOfHookComponents_SurvivesReorderAddRemove()
    {
        using var world = new World();
        var mount = world.Mount(
            static (in ListProps props, ref Hooks _) => ForEach(BuildItems(props.Keys)),
            new ListProps([0, 1, 2, 3, 4]));

        Update([4, 3, 2, 1, 0]);
        Update([0, 1, 2, 3, 4, 5]);
        Update([1, 3]);
        Update([3, 1, 5]);

        mount.Unmount();
        Assert.Equal(0, world.Count);

        void Update(int[] keys)
        {
            mount.Update(new ListProps(keys));
            world.FlushReactive();

            var outputs = world.FindAll<ChildValue>();
            Assert.Equal(keys.Length, outputs.Length);
            Assert.Equal(keys.Select(key => key * 100).ToHashSet(),
                outputs.Select(entity => entity.Get<ChildValue>().Value).ToHashSet());
        }
    }

    [Fact]
    public void ForEachItem_HookStateSurvivesPropsOnlyReconcile()
    {
        using var world = new World();
        var mount = world.Mount(
            static (in int baseValue, ref Hooks _) => ForEach(
                (1, Component(RenderChild, new ChildProps(baseValue)))),
            10);

        var entity = world.FindSingle<ChildValue>();
        world.Send(entity, new BumpEvent());
        world.Send(entity, new BumpEvent());
        world.FlushReactive();

        mount.Update(20);
        world.FlushReactive();

        Assert.Equal(entity, world.FindSingle<ChildValue>());
        Assert.Equal(22, entity.Get<ChildValue>().Value);

        mount.Unmount();
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void EventEffectAndSystem_CleanUpAcrossHookConditionToggles()
    {
        using var world = new World();
        var counter = world.Create(HList.From(new ToggleTickCounter()));
        var effectCalls = new List<string>();
        var mount = world.Mount(
            (in Unit _, ref Hooks hooks) => {
                var visible = hooks.UseState(true);
                return Schedule(
                    default(ToggleSchedule),
                    Group(
                        System<ToggleTickSystem>(),
                        Entity(
                            HList.From(new ToggleControl()),
                            On(
                                visible,
                                static (in ToggleEvent _, in State<bool> state) =>
                                    state.Set(!state.Value))),
                        When(
                            visible.Value,
                            Entity(
                                HList.From(new ToggleMarker()),
                                Group(
                                    Effect(
                                        default(Unit),
                                        (in Unit _) => {
                                            effectCalls.Add("setup");
                                            return default(Unit);
                                        },
                                        (in Unit _) => effectCalls.Add("cleanup")),
                                    On(
                                        visible,
                                        static (in BumpEvent _, in State<bool> state) =>
                                            state.Set(false)))))));
            },
            default(Unit));

        var control = world.FindSingle<ToggleControl>();
        for (var i = 0; i < 2; i++) {
            Assert.Equal(["setup"], effectCalls);
            effectCalls.Clear();
            world.Send(world.FindSingle<ToggleMarker>(), new BumpEvent());
            world.FlushReactive();
            Assert.Empty(world.FindAll<ToggleMarker>());
            Assert.Equal(["cleanup"], effectCalls);
            effectCalls.Clear();

            world.Send(control, new ToggleEvent());
            world.FlushReactive();
        }

        effectCalls.Clear();
        mount.Unmount();
        Assert.Equal(["cleanup"], effectCalls);
        Assert.Equal(counter, world.FindSingle<ToggleTickCounter>());
    }

    [Fact]
    public void RepeatedMountUnmountOfHookTree_NeverLeaksEntities()
    {
        using var world = new World();
        for (var cycle = 0; cycle < 4; cycle++) {
            var mount = world.Mount(
                static (in Unit _, ref Hooks _) => Entity(
                    HList.From(new ParentMarker()),
                    ForEach(BuildItems([0, 1, 2, 3]))),
                default(Unit));

            Assert.Equal(5, world.Count);
            mount.Unmount();
            Assert.Equal(0, world.Count);
        }
    }

    private static ReactiveNode RenderChild(in ChildProps props, ref Hooks hooks)
    {
        var bumps = hooks.UseState(0);
        return Entity(
            HList.From(new ChildValue(props.Base + bumps.Value)),
            On(bumps, static (in BumpEvent _, in State<int> state) => state.Set(state.Value + 1)));
    }

    private static (int Key, ReactiveNode<ComponentTerm<ChildProps>> Value)[]
        BuildItems(int[] keys)
        => [..keys.Select(key => (
            key,
            Component<ChildProps>(
                static (in ChildProps props, ref Hooks _) =>
                    Entity(HList.From(new ChildValue(props.Base))),
                new(key * 100))))];
}

public readonly record struct ParentMarker;
public readonly record struct ChildValue(int Value);
public readonly record struct ToggleMarker;
public readonly record struct ToggleControl;
public readonly record struct ToggleTickCounter;

public readonly record struct BumpEvent : IEvent;
public readonly record struct SetMultiplier(int Value) : IEvent;

public readonly record struct ToggleEvent : IEvent;

public readonly record struct ParentProps(int Seed);
public readonly record struct ChildProps(int Base);
public readonly record struct ListProps(int[] Keys);
public readonly record struct ToggleSchedule;

public sealed class ToggleTickSystem() : SystemBase(Matchers.Of<ToggleTickCounter>());
