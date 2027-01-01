using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class HookComponentTests
{
    [Fact]
    public void StatelessComponent_DoesNotAllocateHookStorage()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var node = Component(
            static (in Unit _, ref Hooks _) => None,
            default(Unit));
        var mount = reconciler.Mount(
            new ReactiveNodeSpec<ComponentTerm<Unit>>(node.Term));
        var component = mount.Cell.Get<Cell>().Slots[0].Entity;

        var storage = typeof(Cell).GetField("States",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(storage);
        Assert.Null(storage.GetValue(component.Get<Cell>()));

        mount.Unmount();
    }

    [Fact]
    public void StateEffectAndEvent_ReconcileAndUnmountTogether()
    {
        using var world = new World();
        var probe = new HookProbe();
        ReactiveComponent<HookCounterProps> component =
            static (in HookCounterProps props, ref Hooks hooks) => {
                var count = hooks.UseState(props.Initial);
                hooks.UseEffect(
                    new HookEffectDependencies(props.Probe, count.Value),
                    static (in HookEffectDependencies dependencies) => {
                        dependencies.Probe.Events.Add(
                            $"setup:{dependencies.Value}");
                        return new HookEffectResource(
                            dependencies.Probe,
                            dependencies.Value);
                    },
                    static (in HookEffectResource resource) =>
                        resource.Probe.Events.Add($"cleanup:{resource.Value}"));

                return Entity(
                    HList.From(new HookCounterValue(count.Value)),
                    On(
                        count,
                        static (in HookClick _, in State<int> state) =>
                            state.Set(state.Value + 1)));
            };

        var mount = world.Mount(component, new HookCounterProps(0, probe));
        var entity = world.FindSingle<HookCounterValue>();

        Assert.Equal(0, entity.Get<HookCounterValue>().Value);
        Assert.Equal(["setup:0"], probe.Events);

        for (var value = 1; value <= 3; value++) {
            world.Send(entity, new HookClick());
            world.FlushReactive();
            Assert.Equal(value, entity.Get<HookCounterValue>().Value);
            Assert.Equal($"cleanup:{value - 1}", probe.Events[^2]);
            Assert.Equal($"setup:{value}", probe.Events[^1]);
        }

        mount.Update(new HookCounterProps(100, probe));
        world.FlushReactive();

        Assert.Equal(3, entity.Get<HookCounterValue>().Value);
        Assert.Equal(7, probe.Events.Count);

        mount.Unmount();

        Assert.Equal([
            "setup:0", "cleanup:0", "setup:1", "cleanup:1",
            "setup:2", "cleanup:2", "setup:3", "cleanup:3",
        ], probe.Events);
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void AddingFirstHookAfterInitialRender_IsRejected()
    {
        using var world = new World();
        ReactiveComponent<bool> component =
            static (in bool enabled, ref Hooks hooks) => {
                if (enabled) {
                    _ = hooks.UseState(0);
                }
                return None;
            };
        var mount = world.Mount(component, false);

        mount.Update(true);

        var error = Assert.Throws<InvalidOperationException>(
            world.FlushReactive);
        Assert.Contains("Hook count changed", error.Message);

        mount.Unmount();
    }

    [Fact]
    public void UseRef_PreservesOneValueAcrossComponentUpdates()
    {
        using var world = new World();
        var probe = new RefProbe();
        var mount = world.Mount(RefComponent.Definition, new(probe, 1));
        world.FlushReactive();

        mount.Update(new(probe, 2));
        world.FlushReactive();

        Assert.Equal(2, probe.Values.Count);
        Assert.Same(probe.Values[0], probe.Values[1]);
    }

    [Fact]
    public void GeneratedHookComponent_CanBeMounted()
    {
        using var world = new World();
        var mount = world.Mount(
            GeneratedHookCounter.Definition,
            new GeneratedHookCounterProps(7));
        var entity = world.FindSingle<GeneratedHookCounterValue>().Get<GeneratedHookCounterValue>();

        Assert.Equal(7, entity.Value);

        mount.Unmount();
        Assert.Equal(0, world.Count);
    }
}

[ReactiveComponent]
public static partial class GeneratedHookCounter
{
    public static ReactiveNode Render(
        in GeneratedHookCounterProps props,
        ref Hooks hooks)
    {
        var count = hooks.UseState(props.Initial);
        return Entity(
            HList.From(new GeneratedHookCounterValue(count.Value)));
    }
}

public sealed class HookProbe
{
    public List<string> Events { get; } = [];
}

public readonly record struct HookCounterProps(int Initial, HookProbe Probe);
public readonly record struct HookCounterValue(int Value);
public readonly record struct HookClick : IEvent;
public readonly record struct HookEffectDependencies(HookProbe Probe, int Value);
public readonly record struct HookEffectResource(HookProbe Probe, int Value);
public readonly record struct GeneratedHookCounterProps(int Initial);
public readonly record struct GeneratedHookCounterValue(int Value);

public sealed class RefProbe
{
    public List<object> Values { get; } = [];
}

public readonly record struct RefProps(RefProbe Probe, int Version);

[ReactiveComponent]
public static partial class RefComponent
{
    public static ReactiveNode Render(in RefProps props, ref Hooks hooks)
    {
        props.Probe.Values.Add(hooks.UseRef(static () => new object()).Value);
        return global::Sia.Reactive.Reactive.None;
    }
}
