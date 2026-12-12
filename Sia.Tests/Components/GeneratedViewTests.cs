using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Sia.Tests.Components;

public partial class GeneratedViewTests
{
    private partial record struct Stats([Sia] int Value, [Sia(Item = "Number")] ImmutableArray<int> Numbers);

    [Fact]
    public void ViewFollowsTheEntityWhenItsOldSlotIsReused()
    {
        using var world = new World();
        var target = world.Create(HList.From(new Stats(11, [])));
        var other = world.Create(HList.From(new Stats(22, [])));
        var view = new Stats.View(target);
        var slot = target.Slot;
        target.Add<byte>(42);
        Assert.Equal(slot, other.Slot);

        var writes = new List<(Entity, int)>();
        world.Dispatcher.Listen<Stats.SetValue>((Entity entity, in Stats.SetValue command) => {
            writes.Add((entity, entity.Get<Stats>().Value));
            return false;
        });
        world.Dispatcher.Listen<Stats.AddNumber>((Entity entity, in Stats.AddNumber command) => {
            writes.Add((entity, entity.Get<Stats>().Numbers[0]));
            return false;
        });

        Assert.Equal(11, view.Value);
        Assert.True(Unsafe.AreSame(ref target.Get<Stats>(), ref view.GetRef()));
        view.Value = 33;
        view.AddNumber(44);

        Assert.Equal(33, target.Get<Stats>().Value);
        Assert.Equal(44, Assert.Single(target.Get<Stats>().Numbers));
        Assert.Equal(22, other.Get<Stats>().Value);
        Assert.Empty(other.Get<Stats>().Numbers);
        Assert.Equal([(target, 33), (target, 44)], writes);
    }

    [Fact]
    public void ForeignWorldCannotWriteOrPublish()
    {
        using var owner = new World();
        using var other = new World();
        var target = owner.Create(HList.From(new Stats(1, [])));
        var notifications = 0;
        foreach (var world in new[] { owner, other }) {
            world.Dispatcher.Listen<Stats.SetValue>((Entity entity, in Stats.SetValue command) => {
                notifications++;
                return false;
            });
        }

        Assert.Throws<ArgumentException>(() => {
            var view = new Stats.View(target, other);
            view.Value = 2;
        });
        Assert.Throws<ArgumentException>(() => new Stats.View(target, other).AddNumber(3));
        Assert.Equal(1, target.Get<Stats>().Value);
        Assert.Empty(target.Get<Stats>().Numbers);
        Assert.Equal(0, notifications);
    }

    [Fact]
    public void ActorOwnershipIsCheckedBeforeWriting()
    {
        using var world = new World();
        var target = world.Create(HList.From(new Stats(1, [])));
        using var actor = new WorldActor(world);
        try {
            Assert.Throws<InvalidOperationException>(() => {
                var view = new Stats.View(target);
                view.Value = 2;
            });
            Assert.Equal(1, target.Get<Stats>().Value);
        }
        finally {
            actor.Complete();
            actor.Run();
        }
    }

    [Fact]
    public void ViewRejectsRemovedComponentsAndRecycledEntities()
    {
        using var world = new World();
        var target = world.Create(HList.From(new Stats(1, [])));
        Assert.Throws<ComponentNotFoundException>(() => {
            var view = new Stats.View(target);
            target.Remove<Stats>();
            view.Value = 2;
        });
        target.Add(new Stats(3, []));
        Entity replacement = default;
        Assert.Throws<ObjectDisposedException>(() => {
            var view = new Stats.View(target);
            target.Destroy();
            replacement = world.Create(HList.From(new Stats(4, [])));
            view.AddNumber(5);
        });
        Assert.Empty(replacement.Get<Stats>().Numbers);
    }

    private partial struct Observed
    {
        public Action<Entity>? OnWrite;
        private int _value;
        private ImmutableArray<int> _numbers;

        [Sia(InjectContext = true)]
        public int Value {
            get => _value;
            set {
                OnWrite?.Invoke(Context<Entity>.Current);
                _value = value;
            }
        }
    }

    // Both declarations must contribute to one View. Computed properties have no setter.
    private partial struct Observed
    {
        [Sia(InjectContext = true, Item = "Number")]
        public ImmutableArray<int> Numbers {
            get => _numbers;
            set {
                OnWrite?.Invoke(Context<Entity>.Current);
                _numbers = value;
            }
        }

        [Sia] public bool HasNumbers => !_numbers.IsDefaultOrEmpty;
    }

    [Fact]
    public void ItemCommandsAndSettersShareTheTargetContext()
    {
        using var world = new World();
        var target = world.Create(HList.From(new Observed { Numbers = [] }));
        var writes = new List<Entity>();
        target.Get<Observed>().OnWrite = writes.Add;
        var view = new Observed.View(target);
        view.Numbers = [1];
        view.AddNumber(2);
        world.Execute(target, new Observed.SetNumber(0, 3));
        world.Execute(target, ref view.GetRef(), new Observed.RemoveNumber(2));
        Assert.Equal(3, Assert.Single(view.Numbers));
        Assert.Equal([target, target, target, target], writes);
    }

    [Fact]
    public void ContextIsScopedToTheWriteAndRestoredBeforeDispatch()
    {
        using var world = new World();
        var outer = world.Create(HList.From(new Observed()));
        var inner = world.Create(HList.From(new Observed()));
        var previous = world.Create();
        var events = new List<(Entity, Entity)>();
        world.Dispatcher.Listen<Observed.SetValue>((Entity entity, in Observed.SetValue command) => {
            events.Add((entity, Context<Entity>.Current));
            return false;
        });
        outer.Get<Observed>().OnWrite = current => {
            Assert.Equal(outer, current);
            world.Execute(inner, ref inner.Get<Observed>(), new Observed.SetValue(1));
            Assert.Equal(outer, Context<Entity>.Current);
        };
        inner.Get<Observed>().OnWrite = current => Assert.Equal(inner, current);

        Context<Entity>.With(previous, () => {
            var view = new Observed.View(outer);
            view.Value = 2;
            Assert.Equal(previous, Context<Entity>.Current);
            outer.Get<Observed>().OnWrite = current => {
                Assert.Equal(outer, current);
                throw new InvalidOperationException();
            };
            Assert.Throws<InvalidOperationException>(() => world.Execute(outer, new Observed.SetValue(3)));
            Assert.Equal(previous, Context<Entity>.Current);
            Assert.Equal(2, view.Value);
        });
        Assert.Equal([(inner, outer), (outer, previous)], events);
    }
}
