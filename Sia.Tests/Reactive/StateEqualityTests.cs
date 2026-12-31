using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class StateEqualityTests
{
    private readonly record struct Capture(State<int> State, int Command);

    private static (ReactiveMount<int> Mount, State<int> State) MountCounter(World world)
    {
        State<int> state = default;
        var mount = world.Mount((in int initial, ref Hooks hooks) => {
            state = hooks.UseState(initial);
            return None;
        }, 1);
        return (mount, state);
    }

    [Fact]
    public void Copies_KeepTheirIdentityThroughUpdatesAndUnmount()
    {
        using var world = new World();
        var (mount, state) = MountCounter(world);
        var (other, otherState) = MountCounter(world);
        var copy = state;
        var hash = state.GetHashCode();

        var comparer = EqualityComparer<State<int>>.Default;
        Assert.False(comparer.Equals(state, otherState));
        other.Unmount();

        state.Set(2);
        world.FlushReactive();

        Assert.Equal(2, copy.Value);
        Assert.True(comparer.Equals(state, copy));
        Assert.Equal(hash, state.GetHashCode());
        Assert.Equal(hash, copy.GetHashCode());

        mount.Unmount();

        Assert.True(comparer.Equals(state, copy));
        Assert.Equal(hash, state.GetHashCode());
        Assert.Throws<ObjectDisposedException>(() => state.Set(3));
    }

    [Fact]
    public void StateIdentity_BelongsToOneHookSlotForTheLifetimeOfItsRoot()
    {
        using var world = new World();
        using var otherWorld = new World();
        var renders = new List<(State<int> First, State<int> Second)>();
        ReactiveNode Render(in int initial, ref Hooks hooks)
        {
            renders.Add((hooks.UseState(initial), hooks.UseState(initial)));
            return None;
        }

        var root = world.Mount(Render, 1);
        var (first, second) = Assert.Single(renders);
        var sibling = world.Mount(Render, 1);
        var siblingState = renders[^1].First;
        var foreign = otherWorld.Mount(Render, 1);
        var foreignState = renders[^1].First;
        Assert.NotEqual(first, second);
        Assert.NotEqual(first, siblingState);
        Assert.NotEqual(first, foreignState);
        var identities = new HashSet<State<int>>();
        foreach (var slots in renders) {
            Assert.True(identities.Add(slots.First));
            Assert.True(identities.Add(slots.Second));
        }

        var copy = first;
        var hash = first.GetHashCode();
        renders.Clear();
        copy.Set(2);
        world.FlushReactive();
        otherWorld.FlushReactive();
        var updated = Assert.Single(renders);
        Assert.Equal(first, updated.First);
        Assert.Equal(second, updated.Second);
        Assert.Equal(hash, updated.First.GetHashCode());
        Assert.Equal(2, first.Value);
        Assert.Equal(1, second.Value);
        Assert.Equal(1, siblingState.Value);
        Assert.Equal(1, foreignState.Value);

        root.Unmount();
        renders.Clear();
        var replacement = world.Mount(Render, 1);
        var current = Assert.Single(renders);
        Assert.NotEqual(first, current.First);
        Assert.NotEqual(second, current.Second);
        Assert.True(identities.Add(current.First));
        Assert.True(identities.Add(current.Second));
        Assert.Equal(first, copy);
        Assert.Equal(hash, copy.GetHashCode());
        Assert.Throws<ObjectDisposedException>(() => copy.Value);
        Assert.Throws<ObjectDisposedException>(() => first.Set(3));
        Assert.Throws<ObjectDisposedException>(() => second.Notify());
        Assert.Equal(1, current.First.Value);
        Assert.Equal(1, current.Second.Value);
        Assert.Equal(1, siblingState.Value);
        Assert.Equal(1, foreignState.Value);

        replacement.Unmount();
        sibling.Unmount();
        foreign.Unmount();
    }

    [Fact]
    public void DefaultHandles_AreEqualAndCanBeHashed()
    {
        State<int> first = default;
        State<int> second = default;

        Assert.True(EqualityComparer<State<int>>.Default.Equals(first, second));
        Assert.True(first.Equals((object)second));
        Assert.False(first.Equals((object)42));
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void EqualRecordCaptures_DoNotAllocateAfterWarmup()
    {
        using var world = new World();
        var (mount, state) = MountCounter(world);
        var first = new Capture(state, 7);
        var second = first;
        for (var index = 0; index < 1024; index++) {
            _ = first == second;
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var allEqual = true;
        for (var index = 0; index < 1024; index++) {
            allEqual &= first == second;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allEqual);
        Assert.Equal(0, allocated);
        mount.Unmount();
    }
}
