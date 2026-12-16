using Sia.Reactors;
using Row = Sia.HList<int, Sia.EmptyHList>;
using Expanded = Sia.HList<long, Sia.HList<int, Sia.EmptyHList>>;

namespace Sia.Tests.Entities;

public sealed class EntityMigrationTests
{
    [Fact]
    public void SiblingResolution_UsesTheWorldOfTheWrapperWhenAnEmptyInnerHostIsRebound()
    {
        using var first = new World();
        using var second = new World();
        var storage = new ArrayEntityHost<Row>();
        using var a = new WorldEntityHost<Row, ArrayEntityHost<Row>>(first, storage);
        using var b = new WorldEntityHost<Row, ArrayEntityHost<Row>>(second, storage);
        Assert.Same(first.GetArrayHost<Expanded>(), a.GetSiblingHost<Expanded>());
        Assert.False(second.TryGetHost<Expanded, ArrayEntityHost<Expanded>>(out _));
        Assert.Same(second.GetArrayHost<Expanded>(), b.GetSiblingHost<Expanded>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Migration_PublishesTheDestinationBeforeComponentEvents(bool native)
    {
        using var world = new World();
        var entity = native ? world.CreateUnmanaged(HList.From(7)) : world.Create(HList.From(7));
        var source = Assert.IsAssignableFrom<IReactiveEntityHost>(entity.Host);
        IReactiveEntityHost target = native ? world.GetUnmanagedArrayHost<Expanded>() : world.GetArrayHost<Expanded>();
        var events = new List<string>();
        source.OnEntityMovedOut += (item, destination) => {
            Assert.Equal(entity, item);
            Assert.Same(target, destination);
            Assert.Same(source, item.Host);
            Assert.Equal(item, source.GetEntity(item.Slot));
            Assert.False(item.Contains<long>());
            Assert.Equal(0, target.Count);
            events.Add("out");
        };
        target.OnEntityMovedIn += (item, origin) => {
            Assert.Equal(entity, item);
            Assert.Same(source, origin);
            Assert.Same(target, item.Host);
            Assert.Equal(item, target.GetEntity(item.Slot));
            Assert.Equal(0, source.Count);
            Assert.Equal(7, item.Get<int>());
            Assert.Equal(42L, item.Get<long>());
            events.Add("in");
        };
        world.Dispatcher.Listen<WorldEvents.Add<long>>((Entity item, in WorldEvents.Add<long> _) => {
            Assert.Same(target, item.Host);
            events.Add("add");
            return false;
        });
        world.Dispatcher.Listen<WorldEvents.Set<long>>((Entity item, in WorldEvents.Set<long> _) => {
            Assert.Equal(42L, item.Get<long>());
            events.Add("set");
            return false;
        });

        entity.Add(42L);

        Assert.Equal(["out", "in", "add", "set"], events);
        Assert.Equal(1, world.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Migration_ObserverFailureClearsReentryGuardAtTheCommitPoint(bool afterMove)
    {
        using var world = new World();
        var source = world.GetArrayHost<Row>();
        var target = world.GetArrayHost<Expanded>();
        var entity = source.Create(HList.From(7));
        var error = new InvalidOperationException("migration observer");
        void Fail(Entity item, IReactiveEntityHost counterpart)
        {
            Assert.Throws<InvalidOperationException>(item.Destroy);
            Assert.Throws<InvalidOperationException>(() => item.Add(1f));
            throw error;
        }

        if (afterMove) target.OnEntityMovedIn += Fail;
        else source.OnEntityMovedOut += Fail;
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => entity.Add(42L)));
        target.OnEntityMovedIn -= Fail;
        source.OnEntityMovedOut -= Fail;

        Assert.Equal(afterMove, entity.Contains<long>());
        Assert.Equal(afterMove ? 0 : 1, source.Count);
        Assert.Equal(afterMove ? 1 : 0, target.Count);
        Assert.Equal(1, world.Count);
        if (!afterMove) entity.Add(42L);
        entity.Remove<long>();
        Assert.Same(source, entity.Host);
        Assert.Equal(7, entity.Get<int>());
        entity.Destroy();
        Assert.Equal(0, world.Count);
    }

    [Fact]
    public void QueryBatch_ObserversReceiveTheOriginalSnapshotInOrder()
    {
        using var world = new World();
        var source = world.GetArrayHost<Row>();
        var target = world.GetArrayHost<Expanded>();
        var original = Enumerable.Range(1, 5).Select(i => source.Create(HList.From(i))).ToArray();
        var moved = new List<Entity>();
        Entity added = default;
        source.OnEntityMovedOut += (item, _) => {
            if (item == original[0]) added = source.Create(HList.From(99));
        };
        target.OnEntityMovedIn += (item, _) => moved.Add(item);

        Assert.False(source.TryAddAll(original, 10L));
        Assert.Empty(moved);
        world.Query(Matchers.Of<int>()).Add(10L);

        Assert.Equal(original, moved);
        Assert.Equal(added, Assert.Single(source));
        Assert.False(added.Contains<long>());
        Assert.All(original, item => Assert.Equal(10L, item.Get<long>()));
        Assert.Equal(6, world.Count);
    }

    [Fact]
    public void Batch_IndexedDestinationAndSourceFallBackToPerEntityIndexUpdates()
    {
        using var world = new World();
        var mapper = world.AcquireAddon<Mapper<string>>();
        var source = world.GetArrayHost<Row>();
        var target = world.GetArrayHost<HList<Sid<string>, Row>>();
        var original = Enumerable.Range(0, 4).Select(i => source.Create(HList.From(i))).ToArray();
        ReadOnlySpan<Sid<string>> keys = [Sid.From("a"), Sid.From("b"), Sid.From("c"), Sid.From("d")];

        Assert.False(source.TryAddAll(original, Sid.From("unused")));
        Assert.Empty(mapper);
        source.AddComponentToAll(keys);
        for (int i = 0; i < original.Length; ++i) {
            Assert.Equal(original[i], mapper[keys[i].Value]);
            Assert.Equal(i, original[i].Get<int>());
        }

        Assert.False(target.TryRemoveAll<Sid<string>>(original));
        target.RemoveHeadComponentFromAll();
        Assert.Empty(mapper);
        Assert.All(original, item => Assert.Same(source, item.Host));
        Assert.Equal(4, world.Count);
    }

    private sealed class FamilyHost<T>(int configuration) : ArrayEntityHost<T>
        where T : struct, IHList
    {
        public FamilyHost() : this(-1) {}
        public int Configuration { get; } = configuration;

        public override IEntityHost<U> GetSiblingHost<U>()
        {
            var world = World!;
            if (world.TryGetHost<U, FamilyHost<U>>(out var sibling)) return sibling;
            return world.AddHost(owner =>
                new WorldEntityHost<U, FamilyHost<U>>(owner, new FamilyHost<U>(Configuration)));
        }
    }

    [Fact]
    public void Migration_CustomSiblingPreservesConfigurationWhenDefaultTargetAlsoExists()
    {
        using var world = new World();
        var source = world.AddHost(owner =>
            new WorldEntityHost<Row, FamilyHost<Row>>(owner, new FamilyHost<Row>(37)));
        var unrelated = world.GetArrayHost<Expanded>();
        var original = new[] { source.Create(HList.From(1)), source.Create(HList.From(2)) };

        Assert.False(source.TryAddAll(original, 9L));
        world.Query(Matchers.Of<int>()).Add(9L);

        var sibling = Assert.IsType<WorldEntityHost<Expanded, FamilyHost<Expanded>>>(original[0].Host);
        Assert.Equal(37, sibling.InnerHost.Configuration);
        Assert.Same(sibling, original[1].Host);
        Assert.Empty(unrelated);
        world.Query(Matchers.Of<long>()).Remove<long>();
        Assert.All(original, item => Assert.Same(source, item.Host));
        Assert.Equal([1, 2], original.Select(item => item.Get<int>()));
    }

    [Fact]
    public void Batch_GrowthAndSwapRemovalKeepHandlesBoundToTheirOwnRows()
    {
        using var world = new World();
        var source = world.GetArrayHost<Row>();
        var target = world.GetArrayHost<Expanded>();
        var occupant = target.Create(HList.From(-1L, -1));
        var original = Enumerable.Range(0, 257).Select(i => source.Create(HList.From(i))).ToArray();
        var all = original.Prepend(occupant).ToArray();

        Assert.False(source.TryAddAll(original.Reverse().ToArray(), 42L));
        Assert.True(source.TryAddAll(original, 42L));
        Assert.Equal(-1L, occupant.Get<long>());
        for (int i = 0; i < original.Length; ++i) {
            Assert.Equal(original[i], target.GetEntity(i + 1));
            Assert.Equal(i + 1, original[i].Slot);
            Assert.Equal(i, original[i].Get<int>());
            Assert.Equal(42L, original[i].Get<long>());
        }

        Assert.True(target.TryRemoveAll<long>(all));
        Assert.Equal(all, source.ToArray());
        var stale = original[2];
        var slot = stale.Slot;
        stale.Destroy();
        Assert.Equal(original[^1], source.GetEntity(slot));
        Assert.Equal(slot, original[^1].Slot);
        Assert.Equal(256, original[^1].Get<int>());
        var replacement = source.Create(HList.From(900));
        Assert.NotEqual(stale, replacement);
        Assert.False(stale.IsValid);
        Assert.Throws<ObjectDisposedException>(stale.Destroy);
        Assert.Equal(900, replacement.Get<int>());
        Assert.Equal(all.Length, world.Count);
    }
}
