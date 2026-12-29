using Sia.Reactive;

using ItemList = Sia.HList<Sia.Tests.Reactive.KeyedValue, Sia.EmptyHList>;

namespace Sia.Tests.Reactive;

public class ReactiveListTests
{
    [Fact]
    public void ForEach_RemovesAllChildrenWhenListBecomesEmpty()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var mount = reconciler.Mount(new ListSpec(ReadOnlyMemory<KeyedValue>.Empty));

        Assert.Empty(world.FindAll<KeyedValue>());

        mount.Update(new ListSpec(new KeyedValue[] { new(int.MinValue, 10), new(int.MaxValue, 20) }));
        reconciler.Flush();
        var items = world.FindAllByKey<KeyedValue, int>(v => v.Key);
        Assert.Equal(2, items.Count);
        Assert.Equal(10, items[int.MinValue].Get<KeyedValue>().Value);
        Assert.Equal(20, items[int.MaxValue].Get<KeyedValue>().Value);

        mount.Update(new ListSpec(ReadOnlyMemory<KeyedValue>.Empty));
        reconciler.Flush();
        Assert.Empty(world.FindAll<KeyedValue>());

        mount.Unmount();
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void ForEach_PreservesKeyIdentityAcrossReorderAndRejectsDuplicates()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var mount = reconciler.Mount(new ListSpec(new KeyedValue[] {
            new(1, 10),
            new(2, 20),
        }));
        var initial = world.FindAllByKey<KeyedValue, int>(v => v.Key);

        mount.Update(new ListSpec(new KeyedValue[] {
            new(2, 21),
            new(1, 11),
        }));
        reconciler.Flush();
        var reordered = world.FindAllByKey<KeyedValue, int>(v => v.Key);

        Assert.Equal(initial[1], reordered[1]);
        Assert.Equal(initial[2], reordered[2]);
        Assert.Equal(21, reordered[2].Get<KeyedValue>().Value);

        mount.Update(new ListSpec(new KeyedValue[] { new(2, 22) }));
        reconciler.Flush();
        var remaining = world.FindAll<KeyedValue>();
        Assert.DoesNotContain(remaining, entity => entity.Get<KeyedValue>().Key == 1);
        Assert.Equal(initial[2], Assert.Single(remaining));

        mount.Update(new ListSpec(new KeyedValue[] { new(2, 1), new(2, 2) }));
        var error = Assert.Throws<InvalidOperationException>(reconciler.Flush);
        Assert.Contains("Duplicate key '2'", error.Message);
        Assert.Equal(initial[2], world.FindSingle<KeyedValue>());
        Assert.Equal(22, initial[2].Get<KeyedValue>().Value);
    }

    [Fact]
    public void ForEach_RollsBackEarlierSiblingsOnDuplicateMountKey()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();

        Assert.Throws<InvalidOperationException>(
            () => reconciler.Mount(new SiblingThenDuplicateForEachSpec()));

        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void ForEach_RecycledStorageDoesNotRetainPreviousItems()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();

        for (var i = 0; i < 4; i++) {
            var mount = reconciler.Mount(new ListSpec(new KeyedValue[] {
                new KeyedValue(i, i * 10),
            }));

            var output = world.FindSingle<KeyedValue>();
            Assert.Equal(i, output.Get<KeyedValue>().Key);

            mount.Unmount();
            Assert.Empty(world.FindAll<KeyedValue>());
        }
    }

    [Fact]
    public void PatchForEach_UpdatesOnlyNamedKeysAndRemovesExplicitKeys()
    {
        using var world = new World();
        var reconciler = world.AcquireAddon<Reconciler>();
        var mount = reconciler.Mount(new PatchListSpec(
            new KeyedValue[] { new(1, 10), new(2, 20) },
            Array.Empty<int>()));
        var initial = world.FindAllByKey<KeyedValue, int>(v => v.Key);

        mount.Update(new PatchListSpec(
            new KeyedValue[] { new(2, 21), new(2, 99) },
            new[] { 1 }));
        var error = Assert.Throws<InvalidOperationException>(reconciler.Flush);
        Assert.Contains("Duplicate key '2'", error.Message);
        var unchanged = world.FindAllByKey<KeyedValue, int>(v => v.Key);
        Assert.Equal(2, unchanged.Count);
        Assert.Equal(initial[1], unchanged[1]);
        Assert.Equal(initial[2], unchanged[2]);
        Assert.Equal(10, unchanged[1].Get<KeyedValue>().Value);
        Assert.Equal(20, unchanged[2].Get<KeyedValue>().Value);

        mount.Update(new PatchListSpec(
            new KeyedValue[] { new(2, 21), new(3, 30) },
            Array.Empty<int>()));
        reconciler.Flush();
        var patched = world.FindAllByKey<KeyedValue, int>(v => v.Key);

        Assert.Equal(initial[1], patched[1]);
        Assert.Equal(initial[2], patched[2]);
        Assert.Equal(21, patched[2].Get<KeyedValue>().Value);
        Assert.Equal(30, patched[3].Get<KeyedValue>().Value);

        mount.Update(new PatchListSpec(Array.Empty<KeyedValue>(), new[] { int.MinValue, 1, 1 }));
        reconciler.Flush();
        var remaining = world.FindAllByKey<KeyedValue, int>(v => v.Key);
        Assert.Equal(2, remaining.Count);
        Assert.DoesNotContain(1, remaining.Keys);
        Assert.Equal(patched[2], remaining[2]);
        Assert.Equal(patched[3], remaining[3]);
    }
}

public readonly record struct KeyedValue(int Key, int Value);

public readonly record struct ListSpec(ReadOnlyMemory<KeyedValue> Items)
    : ISpec<ListSpec, int, ForEachTerm<int, ItemSpec>>
{
    public static ForEachTerm<int, ItemSpec> Expand(
        in ListSpec props,
        in int state,
        in ExpandContext context)
        => Term.ForEach<int, ItemSpec>(
            props.Items.ToArray()
                .Select(static item => Term.Keyed(item.Key, new ItemSpec(item)))
                .ToArray());
}

public readonly record struct PatchListSpec(
    ReadOnlyMemory<KeyedValue> Upserts,
    ReadOnlyMemory<int> Removals)
    : ISpec<PatchListSpec, int, PatchForEachTerm<int, ItemSpec>>
{
    public static PatchForEachTerm<int, ItemSpec> Expand(
        in PatchListSpec props,
        in int state,
        in ExpandContext context)
        => new(
            props.Upserts.ToArray()
                .Select(static item => Term.Keyed(item.Key, new ItemSpec(item)))
                .ToArray(),
            props.Removals);
}

public readonly record struct ItemSpec(KeyedValue Item)
    : ISpec<ItemSpec, int, EntityTerm<ItemList, UnitTerm>>
{
    public static EntityTerm<ItemList, UnitTerm> Expand(
        in ItemSpec props,
        in int state,
        in ExpandContext context)
        => Term.Entity(HList.From(props.Item));
}

public readonly record struct SiblingThenDuplicateForEachSpec
    : ISpec<SiblingThenDuplicateForEachSpec, Unit,
        Group<EntityTerm<HList<KeyedValue, EmptyHList>, UnitTerm>, ForEachTerm<int, ItemSpec>>>
{
    public static Group<EntityTerm<HList<KeyedValue, EmptyHList>, UnitTerm>, ForEachTerm<int, ItemSpec>>
        Expand(in SiblingThenDuplicateForEachSpec props, in Unit state, in ExpandContext context)
        => Term.Group(
            Term.Entity(HList.From(new KeyedValue(0, 0))),
            Term.ForEach<int, ItemSpec>(new Keyed<int, ItemSpec>[] {
                Term.Keyed(1, new ItemSpec(new KeyedValue(1, 1))),
                Term.Keyed(1, new ItemSpec(new KeyedValue(1, 2))),
            }));
}
