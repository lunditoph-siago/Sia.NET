using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class FailedMountTests
{
    private readonly record struct Ping(int Value) : IEvent;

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
