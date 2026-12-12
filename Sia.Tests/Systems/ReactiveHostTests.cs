namespace Sia.Tests.Systems;

public class ReactiveHostTests
{
    private sealed class Host(Exception? error = null)
        : ArrayEntityHost<HList<int, EmptyHList>>, IReactiveEntityHost
    {
        public override bool Equals(object? other) => other is Host;
        public override int GetHashCode() => 0;

        public int Subscriptions => (OnEntityCreated?.GetInvocationList().Length ?? 0)
            + (_released?.GetInvocationList().Length ?? 0);
        public event EntityHandler? OnEntityCreated;

        private EntityHandler? _released;
        public event EntityHandler? OnEntityReleased {
            add {
                _released += value;
                if (error != null) throw error;
            }
            remove => _released -= value;
        }

        public event EntityMigrationHandler? OnEntityMovedIn { add { } remove { } }
        public event EntityMigrationHandler? OnEntityMovedOut { add { } remove { } }
    }

    private static SystemStage CreateStage(World world)
        => SystemChain.Empty.Add(() => new FSystem(
            static (_, _, _, _) => { }, Matchers.Of<int>(), EventUnion.Of<WorldEvents.Add>()))
            .CreateStage(world);

    [Fact]
    public void EqualHostsHaveIndependentSubscriptions()
    {
        using var world = new World();
        var first = new Host();
        world.AddHost<IReactiveEntityHost>(_ => first);
        var second = world.AddHost(_ => new Host());

        using (var stage = CreateStage(world)) {
            Assert.Equal(2, first.Subscriptions);
            Assert.Equal(2, second.Subscriptions);
            Assert.True(world.ReleaseHost<Host>());
            Assert.Equal(2, first.Subscriptions);
            Assert.Equal(0, second.Subscriptions);
        }

        Assert.Equal(0, first.Subscriptions);
    }

    [Fact]
    public void FailedAttachmentReleasesBothPartialAndPreviousSubscriptions()
    {
        using var world = new World();
        var first = new Host();
        world.AddHost<IReactiveEntityHost>(_ => first);
        var failure = new InvalidOperationException("attach");
        var second = world.AddHost(_ => new Host(failure));

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => CreateStage(world)));
        Assert.Equal(0, first.Subscriptions);
        Assert.Equal(0, second.Subscriptions);
    }
}
