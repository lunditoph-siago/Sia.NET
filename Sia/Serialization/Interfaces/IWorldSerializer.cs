using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace Sia.Serialization;

public interface IWorldSerializer
{
    [RequiresUnreferencedCode(
        "Implementations may resolve serialized types by name. Their members must be preserved by the caller.")]
    [RequiresDynamicCode(
        "Implementations may construct generic types and methods at runtime while deserializing.")]
    static abstract void Serialize<TBufferWriter>(ref TBufferWriter writer, World world)
        where TBufferWriter : IBufferWriter<byte>;

    [RequiresUnreferencedCode(
        "Implementations may resolve serialized types by name. Their members must be preserved by the caller.")]
    [RequiresDynamicCode(
        "Implementations may construct generic types and methods at runtime while deserializing.")]
    static abstract void Deserialize(ref ReadOnlySequence<byte> buffer, World world);
}

internal interface IDeserializingEntityHost
{
    void Restore(scoped in EntityBlock block);
}

internal readonly ref struct EntityBlock(
    ReadOnlySpan<EntityId> ids, Span<Entity> entities, Dictionary<EntityId, Entity> map,
    Dictionary<EntityId, Entity>? reserved)
{
    private readonly ReadOnlySpan<EntityId> _ids = ids;
    private readonly Span<Entity> _entities = entities;

    public void Create<TEntity, TInnerHost>(WorldEntityHost<TEntity, TInnerHost> host)
        where TEntity : struct, IHList
        where TInnerHost : notnull, IEntityHost<TEntity>, new()
    {
        for (var i = 0; i < _ids.Length; i++) {
            var id = _ids[i];
            ref var entity = ref _entities[i];
            if (reserved is { } pending && pending.TryGetValue(id, out var handle)) {
                Adopt(host, pending, id, handle, ref entity);
            }
            else {
                host.Create(default, out entity);
            }
            EnsureHost(entity, host);
            map[id] = entity;
        }

        static void Adopt(WorldEntityHost<TEntity, TInnerHost> host, Dictionary<EntityId, Entity> pending,
            EntityId id, Entity handle, ref Entity entity)
        {
            try {
                host.CreateReserved(handle, out entity);
            }
            finally {
                if (entity == handle) pending.Remove(id);
            }
        }
    }

    public void Create(IEntityHost host)
    {
        for (var i = 0; i < _ids.Length; i++) {
            if (reserved?.ContainsKey(_ids[i]) == true) throw UnsupportedReference();
            var entity = _entities[i] = host.Create();
            EnsureHost(entity, host);
            map[_ids[i]] = entity;
        }
    }

    public static void EnsureHost(Entity entity, IEntityHost host)
    {
        if (!ReferenceEquals(entity.Host, host)) {
            throw new InvalidOperationException("The entity was released or moved during deserialization.");
        }
    }

    public static InvalidDataException UnsupportedReference()
        => new("A forward entity reference requires a built-in target host.");
}
