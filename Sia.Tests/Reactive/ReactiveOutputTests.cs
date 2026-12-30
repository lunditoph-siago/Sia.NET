using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class ReactiveOutputTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Component_RebindsEventsWithoutResettingHooksWhenOutputIsRecreated(int next)
    {
        using var world = new World();
        var calls = new List<(int Value, int Instance)>();
        var instances = 0;
        var mount = world.Mount(
            (in int value, ref Hooks _) =>
                Entity(HList.From(value), Component(Listen, value == 1 ? 1 : next)),
            1);
        var query = world.Query(Matchers.Of<int>());
        var original = Assert.Single(query.Hosts.SelectMany(static host => host));
        world.Send(original, new BumpEvent());

        world.ClearHosts();
        var unrelated = world.Create(HList.From(-1));
        mount.Update(2);
        world.FlushReactive();

        var replacement = Assert.Single(query.Hosts.SelectMany(static host => host),
            entity => entity != unrelated);
        Assert.False(original.IsValid);
        world.Send(unrelated, new BumpEvent());
        world.Send(replacement, new BumpEvent());
        Assert.Equal([(1, 1), (next, 1)], calls);
        mount.Unmount();
        Assert.False(replacement.IsValid);
        Assert.True(unrelated.IsValid);

        ReactiveNode Listen(in int value, ref Hooks hooks)
        {
            var instance = hooks.UseRef(() => ++instances);
            return On((value, instance.Value),
                (in BumpEvent _, in (int, int) capture) => calls.Add(capture));
        }
    }

    [Fact]
    public void PatchForEach_RebindsRetainedKeysWhenOutputIsRecreated()
    {
        using var world = new World();
        var calls = new List<int>();
        var mount = world.Mount(
            (in int value, ref Hooks _) => Entity(HList.From(value),
                PatchForEach<int, int, EventActionTerm<BumpEvent, int>>(
                    (scoped in int item) => On(item,
                        (in BumpEvent _, in int key) => calls.Add(key)),
                    value == 1 ? [(1, 10), (2, 20)] : [],
                    value == 1 ? [] : [2])),
            1);

        world.ClearHosts();
        mount.Update(2);
        world.FlushReactive();

        var target = Assert.Single(world.Query(Matchers.Of<int>()).Hosts.SelectMany(static host => host));
        world.Send(target, new BumpEvent());
        Assert.Equal([10], calls);
        mount.Unmount();
        Assert.Equal(0, world.Count);
    }
}
