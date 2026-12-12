#pragma warning disable CS8500 // This takes the address of, gets the size of, or declares a pointer to a managed type

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using CommunityToolkit.HighPerformance;

namespace Sia.Serialization.Binary;

public class BinaryWorldSerializer<THostHeaderSerializer, TComponentSerializer> : IWorldSerializer
    where THostHeaderSerializer : IHostHeaderSerializer
    where TComponentSerializer : IComponentSerializer, new()
{
    private unsafe struct EntitySerializationHandler<TBufferWriter>(
        TComponentSerializer* serializer, TBufferWriter* writer) : IRefGenericHandler<IHList>
        where TBufferWriter : IBufferWriter<byte>
    {
        private struct HeadHandler(
            TComponentSerializer* serializer, TBufferWriter* writer) : IRefGenericHandler
        {
            public void Handle<T>(ref T component)
            {
                if (!(*serializer).Serialize(ref *writer, component)) {
                    throw new InvalidDataException($"Could not serialize component {typeof(T)}.");
                }
            }
        }

        private HeadHandler _headHandler = new(serializer, writer);

        public void Handle<T>(ref T value)
            where T : IHList
        {
            value.HandleHeadRef(ref _headHandler);
            value.HandleTailRef(ref this);
        }
    }

    private unsafe struct EntityDeserializationHandler(
        TComponentSerializer* serializer, ReadOnlySequence<byte>* buffer,
        Dictionary<EntityId, Entity> entityMap)
        : IRefGenericHandler<IHList>
    {
        private struct HeadHandler(
            TComponentSerializer* serializer, ReadOnlySequence<byte>* buffer,
            Dictionary<EntityId, Entity> entityMap)
            : IRefGenericHandler
        {
            public void Handle<T>(ref T component)
            {
                if (!(*serializer).Deserialize(ref *buffer, ref component, entityMap)) {
                    throw new InvalidDataException($"Could not deserialize component {typeof(T)}.");
                }
            }
        }

        private HeadHandler _headHandler = new(serializer, buffer, entityMap);

        public void Handle<T>(ref T value)
            where T : IHList
        {
            value.HandleHeadRef(ref _headHandler);
            value.HandleTailRef(ref this);
        }
    }

    private ref struct RowDeserializer(
        IEntityHost host, ReadOnlySpan<Entity> entities, EntityDeserializationHandler components)
        : IGenericStructTypeHandler<IHList>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;

        public void Handle<T>() where T : struct, IHList
        {
            foreach (var entity in _entities) {
                // Component callbacks can grow storage or replace the entity.
                var row = Unsafe.As<byte, T>(ref entity.GetRowRef(host));
                components.Handle(ref row);
                Unsafe.As<byte, T>(ref entity.GetRowRef(host)) = row;
            }
        }
    }

    [RequiresUnreferencedCode(
        "Calls THostHeaderSerializer.Serialize, which may resolve serialized types by name.")]
    [RequiresDynamicCode(
        "Calls THostHeaderSerializer.Serialize, which may construct generic types and methods at runtime.")]
    public static unsafe void Serialize<TBufferWriter>(ref TBufferWriter writer, World world)
        where TBufferWriter : IBufferWriter<byte>
    {
        var serializer = new TComponentSerializer();
        Span<byte> intSpan = stackalloc byte[4];
        var result = Outcome<Exception>.Success;

        try {
            fixed (TBufferWriter* writerPtr = &writer) {
                var entitySerializer = new EntitySerializationHandler<TBufferWriter>(&serializer, writerPtr);

                foreach (var host in world.Hosts) {
                    if (host.Count == 0) {
                        continue;
                    }

                    THostHeaderSerializer.Serialize(ref writer, host);

                    BinaryPrimitives.WriteInt32BigEndian(intSpan, host.Count);
                    writer.Write(intSpan);

                    foreach (var entity in host) {
                        if (!serializer.Serialize(ref writer, entity.Id)) {
                            throw new InvalidDataException($"Could not serialize entity ID {entity.Id}.");
                        }
                    }
                    foreach (var entity in host) {
                        entity.GetHList(entitySerializer);
                    }
                }
            }
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }
        finally {
            result = DisposeSerializer(ref serializer, result);
        }
        result.ThrowIfFailed();
    }

    [RequiresUnreferencedCode(
        "Calls THostHeaderSerializer.Deserialize, which may resolve serialized types by name.")]
    [RequiresDynamicCode(
        "Calls THostHeaderSerializer.Deserialize, which may construct generic types and methods at runtime.")]
    public static unsafe void Deserialize(ref ReadOnlySequence<byte> buffer, World world)
    {
        var blockIds = new List<EntityId>();
        var declaredIds = new HashSet<EntityId>();
        var entityMap = new DeserializingEntityMap(world);
        var published = new List<Entity>();
        Stack<World.HostRegistration>? registrations = null;
        var serializer = new TComponentSerializer();
        var block = buffer;
        var result = Outcome<Exception>.Success;

        try {
            while (true) {
                IEntityHost? host;
                if (typeof(THostHeaderSerializer) == typeof(ReflectionHostHeaderSerializer)) {
                    host = ReflectionHostHeaderSerializer.Deserialize(ref block, world, out var registration);
                    if (registration is { } added) (registrations ??= new()).Push(added);
                }
                else {
                    host = THostHeaderSerializer.Deserialize(ref block, world);
                }
                if (host == null) {
                    if (entityMap.Reserved is { Count: > 0 }) {
                        throw new InvalidDataException("An entity reference has no target in the serialized world.");
                    }
                    buffer = block;
                    break;
                }

                ReadEntityIds(ref block, ref serializer, entityMap, declaredIds, blockIds);

                var start = published.Count;
                foreach (var id in blockIds) {
                    published.Add(default);
                    ref var entity = ref published.AsSpan()[^1];
                    CreateEntity(host, id, entityMap, ref entity);
                }

                DeserializeRows(host, published.AsSpan()[start..], new(&serializer, &block, entityMap));

                if (entityMap.Reserved is not { Count: > 0 }) {
                    buffer = block;
                    published.Clear();
                    registrations?.Clear();
                }
            }
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
            for (var i = published.Count - 1; i >= 0; --i) {
                result = result.Attempt(published[i], static (in entity) => entity.Host?.Release(entity));
            }
            while (registrations != null && registrations.TryPop(out var registration)) {
                result = world.RollbackHost(registration, result);
            }
        }
        finally {
            result = entityMap.EndRead(result);
            result = DisposeSerializer(ref serializer, result);
        }
        result.ThrowIfFailed();
    }

    private static void DeserializeRows(IEntityHost host, ReadOnlySpan<Entity> entities,
        EntityDeserializationHandler components)
    {
        if (entities.IsEmpty) return;
        if (host is IDeserializingEntityHost { HasFixedLayout: true }) {
            var rows = new RowDeserializer(host, entities, components);
            host.Descriptor.HandleType(ref rows);
            return;
        }

        foreach (ref readonly var entity in entities) {
            EnsureEntityHost(entity, host);
            var row = new RowDeserializer(host, new(in entity), components);
            host.Descriptor.HandleType(ref row);
        }
    }

    private static void ReadEntityIds(ref ReadOnlySequence<byte> block, ref TComponentSerializer serializer,
        DeserializingEntityMap entityMap, HashSet<EntityId> declaredIds, List<EntityId> blockIds)
    {
        var reader = new SequenceReader<byte>(block);
        if (!reader.TryReadBigEndian(out int entityCount) || entityCount < 0) {
            throw new InvalidDataException("Invalid entity count in world data.");
        }

        block = reader.UnreadSequence;
        blockIds.Clear();
        blockIds.EnsureCapacity((int)Math.Min(entityCount, block.Length / sizeof(int)));
        for (var i = 0; i < entityCount; ++i) {
            EntityId id = default;
            if (!serializer.Deserialize(ref block, ref id, entityMap) || id.Value == 0) {
                throw new InvalidDataException("Invalid entity ID in world data.");
            }
            if (!declaredIds.Add(id) || (!entityMap.TryAdd(id, default) && entityMap.Reserved?.ContainsKey(id) != true)) {
                throw new InvalidDataException("Duplicate entity ID in world data.");
            }
            blockIds.Add(id);
        }
    }

    private static void CreateEntity(IEntityHost host, EntityId id, DeserializingEntityMap entityMap, ref Entity entity)
    {
        var reserved = entityMap.Reserved?.GetValueOrDefault(id) ?? default;
        try {
            if (host is not IDeserializingEntityHost worldHost || !worldHost.TryCreate(reserved, out entity)) {
                if (reserved != default) {
                    throw new InvalidDataException("A forward entity reference requires a built-in target host.");
                }
                entity = host.Create();
            }
        }
        finally {
            if (reserved != default && entity == reserved) entityMap.Reserved!.Remove(id);
        }
        EnsureEntityHost(entity, host);
        entityMap[id] = entity;
    }

    private static Outcome<Exception> DisposeSerializer(ref TComponentSerializer serializer, Outcome<Exception> result)
    {
        try {
            serializer.Dispose();
            return result;
        }
        catch (Exception error) {
            return result.Combine(Outcome<Exception>.Failure(error));
        }
    }

    private static void EnsureEntityHost(Entity entity, IEntityHost host)
    {
        if (!ReferenceEquals(entity.Host, host)) {
            throw new InvalidOperationException("The entity was released or moved during deserialization.");
        }
    }
}

public class BinaryWorldSerializer
    : BinaryWorldSerializer<ReflectionHostHeaderSerializer, MemoryPackComponentSerializer>;
