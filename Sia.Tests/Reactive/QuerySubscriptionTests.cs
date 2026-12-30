using Sia.Reactors;

namespace Sia.Tests.Reactive;

public class QuerySubscriptionTests
{
    private readonly record struct Marker;
    private readonly record struct Extra;

    [Fact]
    public void Replay_DetachesEveryHandlerOnFailure()
    {
        using var world = new World();
        var existing = world.Create(HList.From(new Marker()));
        var addedCalls = 0;
        var removedCalls = 0;

        var error = Assert.Throws<InvalidOperationException>(() => {
            _ = new QuerySubscription(
                world.Query<TypeUnion<Marker>>(),
                _ => {
                    addedCalls++;
                    throw new InvalidOperationException("replay failed");
                },
                _ => removedCalls++);
        });

        Assert.Equal("replay failed", error.Message);
        Assert.Equal(1, addedCalls);

        existing.Destroy();
        world.Create(HList.From(new Marker()));
        world.Create(HList.From(new Marker(), new Extra()));
        Assert.Equal(1, addedCalls);
        Assert.Equal(0, removedCalls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Replay_TracksCommittedMigrationsOfPendingEntities(bool abort, bool reenter)
    {
        using var world = new World();
        var first = world.Create(HList.From(new Marker()));
        var pending = world.Create(HList.From(new Marker()));
        var host = (IReactiveEntityHost)first.Host!;
        var query = world.Query<TypeUnion<Marker>>();
        var added = new List<Entity>();
        var removed = new List<Entity>();
        var failure = new InvalidOperationException("abort move");
        EntityMigrationHandler rejectMove = (_, _) => throw failure;

        using var subscription = new QuerySubscription(query, entity => {
            added.Add(entity);
            if (entity != first) return;
            if (abort) {
                host.OnEntityMovedOut += rejectMove;
                try {
                    Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => pending.Remove<Marker>()));
                }
                finally {
                    host.OnEntityMovedOut -= rejectMove;
                }
            }
            else {
                pending.Remove<Marker>();
                if (reenter) pending.Add<Marker>();
            }
        }, removed.Add);

        Entity[] expected = abort || reenter ? [first, pending] : [first];
        Assert.Equal(expected, added);
        Assert.Empty(removed);
        Assert.Equal(expected.Length, query.Count);
    }

    [Fact]
    public void Replay_SkipsInvalidatedEntities()
    {
        using var world = new World();
        var first = world.Create(HList.From(new Marker()));
        var pending = world.Create(HList.From(new Marker()));
        var added = new List<Entity>();
        using var subscription = new QuerySubscription(
            world.Query<TypeUnion<Marker>>(),
            entity => {
                added.Add(entity);
                if (entity == first) first.Host.Dispose();
            },
            _ => {});

        Assert.False(pending.IsValid);
        Assert.Equal([first], added);
    }

    [Fact]
    public void ClearHosts_DetachesHandlersBeforeRemovalCallbacks()
    {
        using var world = new World();
        world.Create(HList.From(new Marker()));
        var removedCalls = 0;
        using var subscription = new QuerySubscription(
            world.Query<TypeUnion<Marker>>(),
            _ => {},
            entity => {
                removedCalls++;
                if (removedCalls == 1) {
                    entity.Destroy();
                }
            });

        world.ClearHosts();

        Assert.Equal(1, removedCalls);
    }
}
