using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class FailedMountTests
{
    private readonly record struct Ping(int Value) : IEvent;

    [Fact]
    public void ReentrantUnmount_DoesNotInstallEffectsWhileRollingBackANestedRoot()
    {
        using var world = new World();
        var ally = world.Mount(static (in int _, ref Hooks _) => None, 0);
        world.GetArrayHost<HList<int, EmptyHList>>().OnEntityReleased += _ => ally.Unmount();
        var failure = new InvalidOperationException("child failed");
        var setups = 0;
        var outer = world.Mount(
            (in bool start, ref Hooks _) => {
                if (start) world.Mount(Parent, 0);
                return None;
            }, false);

        outer.Update(true);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(world.FlushReactive));
        Assert.False(ally.IsMounted);
        Assert.Equal(0, setups);
        world.FlushReactive();
        Assert.Equal(0, setups);
        outer.Unmount();

        ReactiveNode Parent(in int _, ref Hooks hooks)
        {
            hooks.UseEffect(0, (in int value) => {
                setups++;
                return value;
            }, static (in int _) => {});
            return Entity(HList.From(1), Component<int>((in int _, ref Hooks _) => throw failure, 0));
        }
    }

    [Fact]
    public void FlushPassLimit_RollsBackTheUnsettledNestedRootAndKeepsSettledSiblings()
    {
        using var world = new World();
        world.AcquireAddon<Reconciler>().MaxFlushPasses = 3;
        ReactiveMount<int> healthy = default;
        ReactiveMount<int> looping = default;
        var cleanups = 0;
        var outer = world.Mount(
            (in bool start, ref Hooks _) => {
                if (start) {
                    healthy = world.Mount(static (in int x, ref Hooks _) => Entity(HList.From(x)), 1);
                    looping = world.Mount((in int x, ref Hooks _) => Component(Loop, x), 0);
                }
                return None;
            }, false);

        outer.Update(true);
        var error = Assert.Throws<InvalidOperationException>(world.FlushReactive);
        Assert.Contains("did not settle", error.Message);
        Assert.False(looping.IsMounted);
        Assert.True(outer.IsMounted);
        Assert.True(healthy.IsMounted);
        Assert.Equal(3, cleanups);
        world.FlushReactive();
        Assert.Equal(2, world.FindSingle<int>().Get<int>());
        healthy.Unmount();
        outer.Unmount();

        ReactiveNode Loop(in int value, ref Hooks hooks)
        {
            var count = hooks.UseState(value);
            hooks.UseEffect(count.Value,
                (in int current) => {
                    if (current == 2) healthy.Update(2);
                    count.Set(current + 1);
                    return current;
                },
                (in int _) => cleanups++);
            return None;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NestedMount_RollsBackOnlyTheRootWhoseChildFails(bool failDuringSetup)
    {
        using var world = new World();
        var target = world.Create(HList.From(1));
        var failure = new InvalidOperationException("child failed");
        var calls = new List<int>();
        ReactiveMount<int> healthy = default;
        ReactiveMount<int> failed = default;
        var outer = world.Mount(
            (in bool start, ref Hooks _) => {
                if (start) {
                    healthy = world.Mount(Listener, 1);
                    failed = world.Mount(Listener, 2);
                }
                return None;
            }, false);

        outer.Update(true);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(world.FlushReactive));
        Assert.False(failed.IsMounted);
        Assert.True(outer.IsMounted);
        Assert.True(healthy.IsMounted);
        Assert.Equal(1, world.FindSingle<ReactiveValue>().Get<ReactiveValue>().Value);
        world.FlushReactive();
        world.Send(target, new Ping(1));
        Assert.Equal([1], calls);
        healthy.Unmount();
        outer.Unmount();
        Assert.Equal(1, world.Count);

        ReactiveNode Listener(in int id, ref Hooks hooks)
        {
            hooks.UseEvent<Ping, int>(id,
                (Entity _, in Ping _, in int value) => calls.Add(value));
            return Entity(HList.From(new ReactiveValue(id)), Component(Child, id));
        }

        ReactiveNode Child(in int id, ref Hooks hooks)
        {
            if (id == 1) return None;
            if (!failDuringSetup) throw failure;
            hooks.UseEffect(0, (in int _) => throw failure, static (in int _) => {});
            return None;
        }
    }

    [Fact]
    public void Mount_DetachesEarlierEventListenerWhenQueryReplayFails()
    {
        using var world = new World();
        var target = world.Create(HList.From(1));
        var otherCalls = new List<int>();
        var other = world.Mount(
            (in Unit _, ref Hooks hooks) => {
                hooks.UseEvent<Ping, Unit>(default,
                    (Entity _, in Ping message, in Unit _) => otherCalls.Add(message.Value));
                return None;
            },
            default(Unit));

        var failure = new InvalidOperationException("replay failed");
        var calls = new List<int>();
        ReactiveComponent<Unit> component = (in Unit _, ref Hooks hooks) => {
            hooks.UseEvent<Ping, Unit>(default,
                (Entity _, in Ping message, in Unit _) => calls.Add(message.Value));
            hooks.UseQuery<TypeUnion<int>, Unit>(default,
                (Entity entity, in Unit _) => {
                    world.Send(entity, new Ping(1));
                    throw failure;
                },
                static (Entity _, in Unit _) => {});
            return None;
        };

        var error = Assert.Throws<InvalidOperationException>(
            () => world.Mount(component, default(Unit)));

        Assert.Same(failure, error);
        Assert.Equal([1], calls);
        Assert.True(target.IsValid);
        world.Send(target, new Ping(2));
        world.Send(target, new Ping(3));
        world.FlushReactive();
        world.Send(target, new Ping(4));
        Assert.Equal([1, 2, 3, 4], otherCalls);
        Assert.Equal([1], calls);
        other.Unmount();
    }

    [Fact]
    public void Mount_PreservesSetupFailureWhenReentrantCleanupFails()
    {
        using var world = new World();
        var setupFailure = new InvalidOperationException("setup failed");
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        var cleaned = new List<int>();
        ReactiveComponent<Unit> component = (in Unit _, ref Hooks hooks) => {
            hooks.UseEffect(1,
                static (in int value) => value,
                (in int resource) => cleaned.Add(resource));
            hooks.UseEffect(2,
                static (in int value) => value,
                (in int resource) => {
                    cleaned.Add(resource);
                    world.FlushReactive();
                    throw cleanupFailure;
                });
            hooks.UseEffect(3,
                (in int _) => throw setupFailure,
                (in int resource) => cleaned.Add(resource));
            return None;
        };

        var failure = Record.Exception(() => world.Mount(component, default(Unit)));
        var beforeFlush = cleaned.ToArray();
        var deferredFailure = Record.Exception(world.FlushReactive);

        var error = Assert.IsType<AggregateException>(failure);
        Assert.Equal([setupFailure, cleanupFailure], error.InnerExceptions);
        Assert.Equal([2, 1], beforeFlush);
        Assert.Null(deferredFailure);
        Assert.Equal(beforeFlush, cleaned);
    }

    [Fact]
    public void Mount_PreservesPendingSetupOfAnotherRootUntilNextFlush()
    {
        using var world = new World();
        var calls = new List<string>();
        var other = world.Mount(
            (in int dependency, ref Hooks hooks) => {
                hooks.UseEffect(dependency,
                    (in int value) => {
                        calls.Add($"setup {value}");
                        return value;
                    },
                    (in int resource) => calls.Add($"cleanup {resource}"));
                return None;
            },
            0);

        var failure = new InvalidOperationException("render failed");
        ReactiveComponent<Unit> component = (in Unit _, ref Hooks hooks) => {
            var retry = hooks.UseState(false);
            if (retry.Value) throw failure;
            hooks.UseEffect(default(Unit),
                (in Unit _) => {
                    other.Update(1);
                    retry.Set(true);
                    return default(Unit);
                },
                (in Unit _) => calls.Add("rollback"));
            return None;
        };

        var error = Assert.Throws<InvalidOperationException>(
            () => world.Mount(component, default(Unit)));

        Assert.Same(failure, error);
        Assert.Equal(["setup 0", "cleanup 0", "rollback"], calls);
        world.FlushReactive();
        Assert.Equal(["setup 0", "cleanup 0", "rollback", "setup 1"], calls);
        other.Unmount();
        Assert.Equal("cleanup 1", calls[^1]);
    }
}
