namespace Sia.Tests.Events;

public partial class GeneratedEventTests
{
    private static partial class Model
    {
        [SiaEvents]
        public partial class Changes { }

        [SiaEvents]
        public partial class Changes<T>
        {
            public readonly record struct Updated(T Value) : IEvent;
        }
    }

    private sealed class Visitor : List<Type>, IGenericTypeHandler<IEvent>
    {
        public void Handle<T>() where T : IEvent => Add(typeof(T));
    }

    private sealed record Damage(int Amount) : IEvent;

    [Fact]
    public void VisitingEventTypesDoesNotRequireConstructingTheEvents()
    {
        IEventUnion events = EventUnion.Of<Damage>();
        var visitor = new Visitor();
        events.Handle(visitor);
        Assert.Equal(typeof(Damage), Assert.Single(visitor));
        Assert.Equal(visitor, events.EventTypes.Types);
    }

    [Fact]
    public void NestedUnionsEnumerateTheirDeclaredEvents()
    {
        var visitor = new Visitor();
        Model.Changes.HandleEventTypes(visitor);
        Assert.Empty(visitor);
        Assert.Empty(Model.Changes.StaticEventTypes.Types);

        Model.Changes<int>.HandleEventTypes(visitor);
        Assert.Equal(typeof(Model.Changes<int>.Updated), Assert.Single(visitor));
        Assert.Equal(visitor, Model.Changes<int>.StaticEventTypes.Types);
    }
}
