using System.Collections.Immutable;

namespace Sia.Reactors;

public struct Aggregation<TId>
    where TId : notnull, IEquatable<TId>
{
    public readonly record struct EntityAdded(Entity Entity) : IEvent;
    public readonly record struct EntityRemoved(Entity Entity) : IEvent;

    public AggregatorBase<TId>? Aggregator { get; internal set; }
    public TId Id { get; internal set; }
    public Entity First { get; internal set; }
    public readonly IReadOnlySet<Entity> Group {
        get {
            if (_group is not { } group) return ImmutableHashSet<Entity>.Empty;
            group.Exposed = true;
            return group;
        }
    }

    public readonly int Count => _group?.Count ?? 0;

    private uint _generation;
    internal EntitySet? _group {
        readonly get => field is { } group && group.Generation == _generation ? group : null;
        set {
            field = value;
            _generation = value?.Generation ?? 0;
        }
    }
}
