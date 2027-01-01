using System.Buffers;
using System.Collections.Immutable;
using Sia.Serialization.Binary;

namespace Sia.Reactors;

public struct Aggregation<TId> : IBinaryComponent, IImportAnchor
    where TId : notnull
{
    public readonly record struct EntityAdded(Entity Entity) : IEvent;
    public readonly record struct EntityRemoved(Entity Entity) : IEvent;

    private readonly KeyGroup<TId>? _group;
    private readonly long _generation;
    private readonly KeyGroup<TId>? Current => _group?.Generation == _generation ? _group : null;

    public TId Id { get; private set; }
    public readonly AggregatorBase<TId>? Aggregator => Current?.Owner;
    public readonly Entity First => Current?.First ?? default;
    public readonly int Count => Current?.Count ?? 0;
    public readonly IReadOnlySet<Entity> Group => Current?.ProjectedMembers ?? ImmutableHashSet<Entity>.Empty;

    internal Aggregation(KeyGroup<TId> group)
    {
        Id = group.Id;
        _group = group;
        _generation = group.Generation;
    }

    internal readonly bool IsBoundTo(KeyGroup<TId> group) => Current == group;

    readonly bool IBinaryComponent.Write<TWriter>(ref MemoryPackComponentSerializer codec, ref TWriter writer, Entity entity)
        => codec.Serialize(ref writer, Id);

    bool IBinaryComponent.Read(ref MemoryPackComponentSerializer codec, ref ReadOnlySequence<byte> buffer,
        Dictionary<EntityId, Entity> entityMap)
    {
        TId id = default!;
        if (!codec.Deserialize(ref buffer, ref id, entityMap)) return false;
        this = new() { Id = id };
        return true;
    }
}
