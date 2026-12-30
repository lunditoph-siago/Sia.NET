using Sia.Reactive;

using static Sia.Reactive.Reactive;

namespace Sia.Tests.Reactive;

public class ReactiveOutputTests
{
    [Fact]
    public void Invalidate_RetriesInterruptedRecoveryOfAKeyedOutput()
    {
        using var world = new World();
        var failure = new InvalidOperationException("render failed");
        var fail = false;
        var mount = world.Mount(
            (in int _, ref Hooks _) => ForEach<int, int, EntityTerm<HList<int, EmptyHList>, UnitTerm>>(
                Render, [(1, 1)]), 0);
        world.FindSingle<int>().Destroy();
        fail = true;
        mount.Invalidate();
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(world.FlushReactive));
        fail = false;
        world.FlushReactive();
        Assert.Equal(1, world.FindSingle<int>().Get<int>());
        mount.Unmount();

        ReactiveNode<EntityTerm<HList<int, EmptyHList>, UnitTerm>> Render(scoped in int item)
            => fail ? throw failure : Entity(HList.From(item));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Invalidate_RecoversOnlyExpiredOutputsBelowUnchangedKeyedChildren(bool duringRelease)
    {
        using var world = new World();
        var renders = 0;
        var mount = world.Mount(
            (in int _, ref Hooks _) => ForEach<int, ComponentTerm<int>>(
                [(1, Component(Child, 1)), (2, Component(Child, 2))]), 0);
        var first = world.FindAll<int>().Single(e => e.Get<int>() == 1);
        if (duringRelease) {
            world.GetArrayHost<HList<int, EmptyHList>>().OnEntityReleased += _ => {
                if (mount.IsMounted) mount.Invalidate();
            };
        }
        first.Destroy();
        var retained = world.FindSingle<int>();
        if (!duringRelease) mount.Invalidate();
        world.FlushReactive();

        Assert.Equal(2, world.Count);
        Assert.Equal(2, retained.Get<int>());
        Assert.Equal(2, renders);
        Assert.Contains(world.FindAll<int>(), e => e.Get<int>() == 1);
        mount.Unmount();
        Assert.Equal(0, world.Count);

        ReactiveNode Child(in int value, ref Hooks _)
        {
            renders++;
            return Entity(HList.From(value));
        }
    }

    [Fact]
    public void When_AnEmptyFirstSlotPreservesTheFollowingEntityAndChildState()
    {
        using var world = new World();
        var instances = 0;
        var mount = world.Mount(
            (in int value, ref Hooks _) => When(true, Group(
                When(false, Entity(HList.From(-1))),
                Entity(HList.From(value), Component(Child, value)))), 1);
        var original = world.FindSingle<int>();

        mount.Update(2);
        world.FlushReactive();
        Assert.Equal(original, world.FindSingle<int>());
        Assert.Equal(2, original.Get<int>());
        Assert.Equal(1, instances);
        mount.Unmount();
        Assert.Equal(0, world.Count);

        ReactiveNode Child(in int _, ref Hooks hooks)
        {
            hooks.UseRef(() => ++instances);
            return None;
        }
    }

    [Fact]
    public void Component_RetriesInterruptedRebindingWithoutLosingHookState()
    {
        using var world = new World();
        var failure = new InvalidOperationException("render failed");
        var renders = 0;
        var instances = 0;
        var calls = new List<int>();
        var mount = world.Mount(
            (in int value, ref Hooks _) => Entity(HList.From(value), Component(Listen, 1)), 1);
        world.ClearHosts();
        mount.Update(2);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(world.FlushReactive));

        mount.Update(3);
        world.FlushReactive();
        world.Send(world.FindSingle<int>(), new BumpEvent());
        Assert.Equal([1], calls);
        Assert.Equal(3, renders);
        mount.Unmount();

        ReactiveNode Listen(in int _, ref Hooks hooks)
        {
            var instance = hooks.UseRef(() => ++instances);
            if (++renders == 2) throw failure;
            return On(instance.Value, (in BumpEvent _, in int id) => calls.Add(id));
        }
    }

    [Fact]
    public void Invalidate_RestoresMissingOutputInsideActiveConditionAndKeepsChildState()
    {
        using var world = new World();
        var renders = 0;
        var instances = 0;
        var calls = new List<int>();
        var mount = world.Mount(
            (in int value, ref Hooks _) => When(true,
                Entity(HList.From(value), Component(Listen, 1))), 1);
        mount.Invalidate();
        world.FlushReactive();
        Assert.Equal(1, renders);
        world.ClearHosts();
        mount.Invalidate();
        world.FlushReactive();

        world.Send(world.FindSingle<int>(), new BumpEvent());
        Assert.Equal([1], calls);
        Assert.Equal(2, renders);
        mount.Unmount();

        ReactiveNode Listen(in int _, ref Hooks hooks)
        {
            renders++;
            var instance = hooks.UseRef(() => ++instances);
            return On(instance.Value, (in BumpEvent _, in int id) => calls.Add(id));
        }
    }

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
