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
    private Removal? _spareRemoval;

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
            var id = entity.Get<Sid<TId>>().Value;
            if (entity.GetStateUnchecked().Releasing) owner._maps.TryAdd(id, entity);
            else owner._maps[id] = entity;
            return default;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination)
        {
            var id = entity.Get<Sid<TId>>().Value;
            if (destination is null) {
                owner.RemoveMap(entity, id);
                return default;
            }

            var removal = owner._spareRemoval ?? new Removal(owner);
            owner._spareRemoval = null;
            removal.Id = id;
            return new(entity, null, removal.Commit);
        }
    }

    private sealed class Removal
    {
        private readonly Mapper<TId> _owner;
        public readonly Func<Entity, Entity, bool> Commit;
        public TId Id = default!;

        public Removal(Mapper<TId> owner)
        {
            _owner = owner;
            Commit = Apply;
        }

        private bool Apply(Entity member, Entity _)
        {
            var id = Id;
            Id = default!;
            _owner._spareRemoval = this;
            _owner.RemoveMap(member, id);
            return false;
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
