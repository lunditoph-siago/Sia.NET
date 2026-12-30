using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia.Reactors;

public class Mapper<TId> : ReactorBase<TypeUnion<Sid<TId>>>, IReadOnlyDictionary<TId, Entity>
    where TId : notnull, IEquatable<TId>
{
    public IEnumerable<TId> Keys => _maps.Keys;
    public IEnumerable<Entity> Values => _maps.Values;

    public int Count => _maps.Count;

    public Entity this[TId key] => _maps[key];

    private readonly Dictionary<TId, Entity> _maps = [];

    protected override QuerySubscription Subscribe(IReactiveEntityQuery query)
    {
        // Group callbacks can reenter and must see the new mapping.
        ref var index = ref World.ComponentIndex<Sid<TId>>();
        index = OnEntityIdChanged + index;
        return QuerySubscription.Index(query, new Entries(this));
    }

    public override void OnUninitialize(World world)
    {
        EnsureRegistration(world);
        world.ComponentIndex<Sid<TId>>() -= OnEntityIdChanged;
        _maps.Clear();
        base.OnUninitialize(world);
    }

    private readonly struct Entries(Mapper<TId> owner) : IEntityIndex
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IndexChange Add(Entity entity, IReactiveEntityHost? source)
        {
            owner._maps[entity.Get<Sid<TId>>().Value] = entity;
            return default;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination)
        {
            owner.RemoveMap(entity, entity.Get<Sid<TId>>().Value);
            return default;
        }
    }

    private void OnEntityIdChanged(Entity entity, Sid<TId> previous, Sid<TId> current)
    {
        RemoveMap(entity, previous.Value);
        _maps[current.Value] = entity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveMap(Entity entity, in TId id)
    {
        if (!_maps.Remove(id, out var removedEntity)) {
            return;
        }
        if (removedEntity != entity) {
            _maps[id] = removedEntity;
        }
    }

    public bool ContainsKey(TId key)
        => _maps.ContainsKey(key);

    public bool TryGetValue(TId key, [MaybeNullWhen(false)] out Entity value)
        => _maps.TryGetValue(key, out value);

    public IEnumerator<KeyValuePair<TId, Entity>> GetEnumerator()
        => _maps.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator()
        => _maps.GetEnumerator();
}
