using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using CommunityToolkit.HighPerformance;

namespace Sia.Serialization.Binary;

// Entity handles captured by component formatters keep their identity when a later block publishes them.
internal sealed class DeserializingEntityMap(World world) : Dictionary<EntityId, Entity>
{
    private World? _world = world;
    private Dictionary<EntityId, Entity>? _reserved;

    public bool HasPendingReferences => _reserved is { Count: > 0 };

    public bool TryDeclare(EntityId id)
        => TryAdd(id, default) || _reserved?.ContainsKey(id) == true;

    public ReadOnlySpan<Entity> Restore(IEntityHost host, scoped ReadOnlySpan<EntityId> ids, List<Entity> staged)
    {
        var start = staged.Count;
        staged.EnsureCapacity(checked(start + ids.Length));
        if (host is IDeserializingEntityHost target) {
            var block = new EntityBlock(this, ids, staged);
            target.Restore(ref block);
        }
        else {
            if (host is IReactiveEntityHost) {
                throw new InvalidDataException("A reactive import host must use WorldEntityHost to defer creation notifications.");
            }
            foreach (var id in ids) {
                if (_reserved?.ContainsKey(id) == true) ThrowUnsupportedReference();
                var entity = host.Create();
                staged.Add(entity);
                if (entity.Host != host) ThrowHostChanged();
                this[id] = entity;
            }
        }
        return staged.AsSpan()[start..];
    }

    private readonly ref struct EntityBlock(
        DeserializingEntityMap map, ReadOnlySpan<EntityId> ids, List<Entity> staged)
        : IDeserializingEntityHost.IBlock
    {
        private readonly ReadOnlySpan<EntityId> _ids = ids;

        public void Create<TEntity, TInnerHost>(WorldEntityHost<TEntity, TInnerHost> host)
            where TEntity : struct, IHList
            where TInnerHost : notnull, IEntityHost<TEntity>, new()
        {
            foreach (var id in _ids) {
                staged.Add(default);
                ref var entity = ref staged.AsSpan()[^1];
                if (map._reserved is { } pending && pending.TryGetValue(id, out var handle)) {
                    Adopt(host, pending, id, handle, ref entity);
                }
                else {
                    host.StageRow(out entity);
                }
                if (entity.Host != host) ThrowHostChanged();
                map[id] = entity;
            }

            static void Adopt(WorldEntityHost<TEntity, TInnerHost> host, Dictionary<EntityId, Entity> pending,
                EntityId id, Entity handle, ref Entity entity)
            {
                try {
                    if (!host.TryCreateReserved(handle, out entity)) ThrowUnsupportedReference();
                }
                finally {
                    if (entity == handle) pending.Remove(id);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    public static void ThrowHostChanged()
        => throw new InvalidOperationException("The entity was released or moved during deserialization.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowUnsupportedReference()
        => throw new InvalidDataException("A forward entity reference requires a built-in target host.");

    public Entity? Reserve(EntityId id)
    {
        if (_world == null) return null;
        var entity = _world.EntityStates.Rent();
        Add(id, entity);
        (_reserved ??= []).Add(id, entity);
        return entity;
    }

    public Outcome<Exception> EndRead(Outcome<Exception> result)
    {
        var owner = _world!;
        _world = null;
        if (_reserved is { } reserved) {
            foreach (var (id, entity) in reserved) {
                Remove(id);
                result = result.Attempt((owner, entity), static (in item) =>
                    item.owner.Dispatcher.DetachEntityListeners(item.entity));
                owner.EntityStates.Return(entity.GetStateUnchecked());
            }
            _reserved = null;
        }
        return result;
    }
}
