#pragma warning disable CS8500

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
        TComponentSerializer* serializer, TBufferWriter* writer, Entity entity) : IRefGenericHandler<IHList>
        where TBufferWriter : IBufferWriter<byte>
    {
        private struct HeadHandler(
            TComponentSerializer* serializer, TBufferWriter* writer, Entity entity) : IRefGenericHandler
        {
            public void Handle<T>(ref T component)
            {
                var written = typeof(TComponentSerializer) == typeof(MemoryPackComponentSerializer)
                    ? Unsafe.As<TComponentSerializer, MemoryPackComponentSerializer>(ref *serializer)
                        .Serialize(ref *writer, component, entity)
                    : (*serializer).Serialize(ref *writer, component);
                if (!written) {
                    throw new InvalidDataException($"Could not serialize component {typeof(T)}.");
                }
            }
        }

        private HeadHandler _headHandler = new(serializer, writer, entity);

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
            foreach (ref readonly var entity in _entities) {
                // Component callbacks can grow storage or replace the entity.
                var row = Unsafe.As<byte, T>(ref entity.GetRowRef(host));
                components.Handle(ref row);
                Unsafe.As<byte, T>(ref entity.GetRowRef(host)) = row;
            }
        }
    }

    private struct ImportBlock(IEntityHost host, int start, int count)
    {
        public readonly IEntityHost Host = host;
        public readonly int Start = start;
        public readonly int Count = count;
        public int Notified;
    }

    [RequiresUnreferencedCode(
        "Calls THostHeaderSerializer.Serialize, which may resolve serialized types by name.")]
    [RequiresDynamicCode(
        "Calls THostHeaderSerializer.Serialize, which may construct generic types and methods at runtime.")]
    public static unsafe void Serialize<TBufferWriter>(ref TBufferWriter writer, World world)
        where TBufferWriter : IBufferWriter<byte>
    {
        if (world.HostCallbackDepth != 0 || world.HasUnfinishedDisposals) {
            foreach (var host in world.Hosts) {
                foreach (var entity in host) {
                    if (entity.GetStateUnchecked().Move == EntityState.MoveStatus.Staged) {
                        throw new InvalidOperationException(EntityState.UnpublishedMessage);
                    }
                }
            }
        }
        var serializer = new TComponentSerializer();
        Span<byte> intSpan = stackalloc byte[4];
        var result = Outcome<Exception>.Success;

        try {
            fixed (TBufferWriter* writerPtr = &writer) {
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
                        entity.GetHList(new EntitySerializationHandler<TBufferWriter>(&serializer, writerPtr, entity));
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
    public static void Deserialize(ref ReadOnlySequence<byte> buffer, World world)
    {
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        world.BeginHostCallback();
        var previous = world.Publishing;
        Exception? failure = null;
        try {
            Import(ref buffer, world);
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            world.Publishing = previous;
            world.EndHostCallback(failure);
        }
    }

    [RequiresUnreferencedCode("Host headers can resolve serialized types by name.")]
    [RequiresDynamicCode("Host headers can construct generic host types at runtime.")]
    private static unsafe void Import(ref ReadOnlySequence<byte> buffer, World world)
    {
        var blockIds = new List<EntityId>();
        var declaredIds = new HashSet<EntityId>();
        var entityMap = new DeserializingEntityMap(world);
        var staged = new List<Entity>();
        var blocks = new List<ImportBlock>();
        var anchors = 0;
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
                    if (entityMap.HasPendingReferences) {
                        throw new InvalidDataException("An entity reference has no target in the serialized world.");
                    }
                    break;
                }

                ReadEntityIds(ref block, ref serializer, entityMap, declaredIds, blockIds);
                if (blockIds.Count > 0) {
                    var batch = new ImportBlock(host, staged.Count, blockIds.Count);
                    if (host.Descriptor.Components.Any(static component => typeof(IImportAnchor).IsAssignableFrom(component.Type))) {
                        blocks.Insert(anchors++, batch);
                    }
                    else {
                        blocks.Add(batch);
                    }
                    var rows = entityMap.Restore(host, blockIds.AsSpan(), staged);
                    DeserializeRows(host, rows, new(&serializer, &block, entityMap));
                }
            }
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }
        finally {
            result = entityMap.EndRead(result);
            result = DisposeSerializer(ref serializer, result);
        }
        if (result.IsSuccess) {
            world.Publishing = new(staged, world.Publishing);
            try {
                foreach (ref var batch in blocks.AsSpan()) {
                    if (batch.Host is IDeserializingEntityHost target) {
                        target.Publish(staged.AsSpan().Slice(batch.Start, batch.Count), ref batch.Notified);
                    }
                }
                buffer = block;
                return;
            }
            catch (Exception error) {
                result = Outcome<Exception>.Failure(error);
            }
        }

        for (var b = blocks.Count - 1; b >= 0; b--) {
            var batch = blocks[b];
            for (var i = batch.Notified - 1; i >= 0; i--) {
                result = world.RollbackImport(staged[batch.Start + i], registrations, result);
            }
        }
        for (var b = blocks.Count - 1; b >= 0; b--) {
            var batch = blocks[b];
            var count = Math.Min(batch.Count, staged.Count - batch.Start);
            for (var i = count - 1; i >= batch.Notified; i--) {
                result = world.RollbackImport(staged[batch.Start + i], registrations, result);
            }
        }
        while (registrations != null && registrations.TryPop(out var registration)) {
            result = world.RollbackHost(registration, result);
        }
        result.ThrowFailure();
    }

    private static void DeserializeRows(IEntityHost host, scoped ReadOnlySpan<Entity> entities,
        EntityDeserializationHandler components)
    {
        if (host is IEntityRowSource { FixedRows: { } storage }) {
            var rows = new RowDeserializer(host, entities, components);
            storage.Descriptor.HandleType(ref rows);
            return;
        }

        foreach (ref readonly var entity in entities) {
            if (entity.Host != host) throw new InvalidOperationException(DeserializingEntityMap.HostChangedMessage);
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
        var count = (int)Math.Min(entityCount, block.Length / sizeof(int));
        blockIds.EnsureCapacity(count);
        declaredIds.EnsureCapacity(count);
        entityMap.EnsureCapacity(count);
        for (var i = 0; i < entityCount; ++i) {
            EntityId id = default;
            if (!serializer.Deserialize(ref block, ref id, entityMap) || id.Value == 0) {
                throw new InvalidDataException("Invalid entity ID in world data.");
            }
            if (!declaredIds.Add(id) || !entityMap.TryDeclare(id)) {
                throw new InvalidDataException("Duplicate entity ID in world data.");
            }
            blockIds.Add(id);
        }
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
}

public class BinaryWorldSerializer
    : BinaryWorldSerializer<ReflectionHostHeaderSerializer, MemoryPackComponentSerializer>;
