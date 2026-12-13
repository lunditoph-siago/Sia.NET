using System.Buffers;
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
    public readonly IReadOnlySet<Entity> Group =>
        _group ?? (IReadOnlySet<Entity>)ImmutableHashSet<Entity>.Empty;

    public readonly int Count => _group!.Count;
    public readonly bool IsReadOnly => false;

    internal AggregationMembers? _group;
}

internal sealed class AggregationMembers : HashSet<Entity>
{
    private Entity[]? _order;
    private int _next;

    public new bool Add(Entity entity)
    {
        if (!base.Add(entity)) return false;
        if (_next != 0) ResetOrder();
        return true;
    }

    public void ResetOrder()
    {
        _next = 0;
        if (_order is null) return;
        ArrayPool<Entity>.Shared.Return(_order, clearArray: true);
        _order = null;
    }

    public Entity NextFirst()
    {
        if (_order is null) {
            // A single replacement needs no snapshot. Repeated removals would rescan the same holes.
            if (_next == 0) {
                _next++;
                return this.First();
            }
            _order = ArrayPool<Entity>.Shared.Rent(Count);
            CopyTo(_order);
            _next = 0;
        }
        Entity member;
        do {
            member = _order[_next++];
        } while (!Contains(member));
        return member;
    }
}
