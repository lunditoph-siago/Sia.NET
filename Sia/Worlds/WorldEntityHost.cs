#pragma warning disable CS8500

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

using static Sia.WorldHostUtils;

public sealed class WorldEntityHost<TEntity, TInnerHost> : WorldEntityHost, IEntityHost<TEntity>
    where TEntity : struct, IHList
    where TInnerHost : IEntityHost<TEntity>, new()
{
    private readonly unsafe struct SiblingInnerHostGetter<UEntity>(World world, IEntityHost<UEntity>* host)
        : IGenericConcreteTypeHandler<IEntityHost<UEntity>>
        where UEntity : struct, IHList
    {
        public void Handle<UInnerHost>()
            where UInnerHost : IEntityHost<UEntity>, new()
            => *host = world.AcquireHost<UEntity, UInnerHost>();
    }

    internal override bool IsExactArrayHost => ManagedHost is not null;
    internal override bool HasFixedLayout => ManagedHost is not null || NativeHost is not null;

    internal override ReadOnlySpan<Entity> EntityHandles
        => ManagedHost is { } managed ? managed.EntityHandles
            : NativeHost is { } native ? native.EntityHandles : UnsafeGetEntitySpan();

    internal ArrayEntityHost<TEntity>? ManagedHost { get; }
    internal UnmanagedArrayEntityHost<TEntity>? NativeHost { get; }

    private static THost? ExactHost<THost>(TInnerHost inner) where THost : class, IEntityHost<TEntity>
        => typeof(TInnerHost) == typeof(THost) && inner.GetType() == typeof(THost)
            ? Unsafe.As<THost>(inner) : null;

    private PendingReleases? _pendingReleases;

    internal EntityOwner Owner { get; }
    public TInnerHost InnerHost { get; }

    public override bool Contains(Entity entity) => InnerHost.Contains(entity);
    public override bool IsClosed => IsDisposed || InnerHost.IsClosed || World.IsClosingHost(this);
    public override Type EntityType => InnerHost.EntityType;
    public override EntityDescriptor Descriptor => InnerHost.Descriptor;

    public override int Capacity => InnerHost.Capacity;
    public override int Count => InnerHost.Count;
    public override int Version => InnerHost.Version;

    public override bool TryGetSequentialBytes(out Span<byte> bytes)
        => InnerHost.TryGetSequentialBytes(out bytes);

    public WorldEntityHost(World world, TInnerHost innerHost) : base(world)
    {
        innerHost.OnInitialize(world);
        InnerHost = innerHost;
        ManagedHost = ExactHost<ArrayEntityHost<TEntity>>(innerHost);
        NativeHost = ExactHost<UnmanagedArrayEntityHost<TEntity>>(innerHost);
        Owner = EntityOwner.Bind(this);
    }

    public WorldEntityHost(World world) : base(world)
    {
        var inner = new TInnerHost();
        try {
            inner.OnInitialize(world);
        }
        catch (Exception error) {
            Outcome<Exception>.Failure(error).Attempt(inner.Dispose).ThrowIfFailed();
            throw;
        }
        InnerHost = inner;
        ManagedHost = ExactHost<ArrayEntityHost<TEntity>>(inner);
        NativeHost = ExactHost<UnmanagedArrayEntityHost<TEntity>>(inner);
        Owner = EntityOwner.Bind(this);
    }

    public override unsafe IEntityHost<UEntity> GetSiblingHost<UEntity>()
    {
        if (ManagedHost is not null) {
            return World.AcquireHost<UEntity, ArrayEntityHost<UEntity>>();
        }
        if (NativeHost is not null) {
            return World.AcquireHost<UEntity, UnmanagedArrayEntityHost<UEntity>>();
        }
        IEntityHost<UEntity>? host = null;
        InnerHost.GetSiblingHostType<UEntity, SiblingInnerHostGetter<UEntity>>(
            new(World, &host));
        return host!;
    }

    public override IEnumerator<Entity> GetEnumerator() => InnerHost.GetEnumerator();

    private protected override void DisposeStorage() => InnerHost.Dispose();

    public override Entity Create() => Create(default!);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity Create(in TEntity initial) => Create(initial, out _);

    public void CreateMany(scoped ReadOnlySpan<TEntity> rows)
    {
        if (rows.IsEmpty) return;
        World.EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (ManagedHost is { } managed && TEntity.IsStandard && !HasCreationObservers) {
            World.BeginHostOperation();
            Exception? failure = null;
            try {
                managed.EnsureRowCapacity(checked(managed.Count + rows.Length));
                if (!HasCreationObservers) {
                    foreach (ref readonly var row in rows) {
                        managed.AddRowWithinCapacity(World.EntityStates.Rent(), row, managed.Count, Owner);
                        World.Count++;
                    }
                    return;
                }
            }
            catch (Exception error) {
                failure = error;
                throw;
            }
            finally {
                World.EndHostOperation(failure);
            }
        }
        else if (InnerHost is BufferEntityHost<TEntity, UnmanagedArrayBuffer<TEntity>> native
            && rows.Overlaps(native.Storage.AsSpan())) {
            rows = rows.ToArray();
        }
        foreach (ref readonly var row in rows) Create(row);
    }

    internal override bool TryCreate(Entity reserved, out Entity entity)
    {
        if (reserved == default) {
            Create(default, out entity);
            return true;
        }

        World.EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(IsClosed, this);
        World.BeginHostOperation();
        Exception? operationFailure = null;
        try {
            if (InnerHost.GetType() == typeof(ArrayEntityHost<TEntity>) && InnerHost is ArrayEntityHost<TEntity> managed) {
                managed.CreateReserved(reserved);
            }
            else if (InnerHost.GetType() == typeof(UnmanagedArrayEntityHost<TEntity>)
                && InnerHost is UnmanagedArrayEntityHost<TEntity> unmanaged) {
                unmanaged.CreateReserved(reserved);
            }
            else {
                entity = default;
                return false;
            }
            entity = reserved;
            PublishCreated<TEntity>(reserved, Owner);
            return true;
        }
        catch (Exception error) {
            operationFailure = error;
            throw;
        }
        finally {
            World.EndHostOperation(operationFailure);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity Create(in TEntity initial, out Entity acquired)
    {
        World.EnsureOwnerThread();
        var value = initial;
        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (ManagedHost is { } managed && TEntity.IsStandard && !HasCreationObservers
            && managed.HasRowCapacity(checked(managed.Count + 1))) {
            managed.ThrowIfGrowingRows();
            acquired = managed.AddRowWithinCapacity(World.EntityStates.Rent(), value, managed.Count, Owner);
            World.Count++;
            return acquired;
        }
        return CreateAndNotify(value, out acquired);

        Entity CreateAndNotify(in TEntity value, out Entity acquired)
        {
            World.BeginHostOperation();
            Exception? failure = null;
            try {
                var entity = InnerHost.Create(value);
                acquired = entity;
                PublishCreated<TEntity>(entity, Owner);
                return entity;
            }
            catch (Exception error) {
                failure = error;
                throw;
            }
            finally {
                World.EndHostOperation(failure);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void Release(Entity entity)
    {
        World.EnsureOwnerThread();
        var state = GetEntityState(entity);
        if (state.NotifyingMigration) {
            throw new InvalidOperationException("Cannot release an entity during a migration callback.");
        }
        if (state.Releasing) {
            return;
        }
        if (World.Dispatcher.IsSending) {
            DeferRelease(entity);
            state.Releasing = true;
            return;
        }
        state.Releasing = true;
        Release<TEntity, TInnerHost>(entity, state, InnerHost);
    }

    private sealed class PendingReleases(Action release) : Queue<Entity>
    {
        public readonly Action Release = release;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DeferRelease(Entity entity)
    {
        var pending = _pendingReleases ??= new(ReleasePending);
        pending.EnsureCapacity(pending.Count + 1);
        World.Dispatcher.RunAfterSend(pending.Release);
        pending.Enqueue(entity);
    }

    private void ReleasePending()
    {
        var entity = _pendingReleases!.Dequeue();
        if (!entity.IsValid) return;
        var state = entity.GetStateUnchecked();
        if (!ReferenceEquals(state.Host, this)) {
            state.Releasing = false;
            throw new InvalidOperationException("Entity changed its host while release was pending.");
        }
        Release<TEntity, TInnerHost>(entity, state, InnerHost);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TEntity GetOwnedRef(Entity entity)
    {
        World.EnsureOwnerThread();
        var state = entity.GetState();
        if (!ReferenceEquals(state.Host, this)) ThrowOwnedHostChanged();
        return ref InnerHost.GetRef(state.Slot);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void NotifyOwnedSet<T>(Entity entity)
    {
        World.EnsureOwnerThread();
        if (!ReferenceEquals(entity.Host, this)) ThrowOwnedHostChanged();
        World.Dispatcher.Send<WorldEvents.Set<T>>(entity);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowOwnedHostChanged()
        => throw new InvalidOperationException("Owned output changed its host.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void Add<TComponent>(Entity entity, in TComponent initial)
    {
        World.EnsureOwnerThread();
        var state = GetEntityState(entity);
        state.EnsureCanMigrate();
        if (ManagedHost is { } managed) {
            managed.AddDefault(entity, state, initial);
        }
        else if (NativeHost is { } unmanaged) {
            unmanaged.AddDefault(entity, state, initial);
        }
        else {
            InnerHost.Add(entity, initial);
        }
        World.Dispatcher.SendAddAndSet<TComponent>(entity);
    }

    public override bool TryAddAll<TComponent>(ReadOnlySpan<Entity> entities, in TComponent initial)
    {
        if (ManagedHost is not null) return new EntityBatch(this, entities).TryAdd(initial);
        if (entities.Length == 1 && InnerHost is BufferEntityHost<TEntity, ArrayBuffer<TEntity>> small
            && InnerHost.GetType() == typeof(TInnerHost) && small.UsesDefaultBatchAdd<TInnerHost>()) return false;
        if (!World.Dispatcher.HasNoTypedListeners<WorldEvents.Add<TComponent>>()
            || !World.Dispatcher.HasNoTypedListeners<WorldEvents.Set<TComponent>>()
            || !CanTryBatch(entities)) return false;
        if (InnerHost is BufferEntityHost<TEntity, ArrayBuffer<TEntity>> buffer
            && buffer.TryAutoBatchAdd(this, entities, initial)) return true;
        return InnerHost.TryAddAll(entities, initial);
    }

    public override bool TryRemoveAll<TComponent>(ReadOnlySpan<Entity> entities)
    {
        if (ManagedHost is not null) return new EntityBatch(this, entities).TryRemove<TComponent>();
        if (entities.Length == 1 && InnerHost is BufferEntityHost<TEntity, ArrayBuffer<TEntity>> small
            && InnerHost.GetType() == typeof(TInnerHost) && small.UsesDefaultBatchRemove<TInnerHost>()) return false;
        if (!World.Dispatcher.HasNoTypedListeners<WorldEvents.Remove<TComponent>>() || !CanTryBatch(entities)) return false;
        if (InnerHost is BufferEntityHost<TEntity, ArrayBuffer<TEntity>> buffer
            && buffer.TryAutoBatchRemove<TComponent, TInnerHost>(this, entities)) return true;
        return InnerHost.TryRemoveAll<TComponent>(entities);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void AddMany<TList>(Entity entity, in TList list)
    {
        World.EnsureOwnerThread();
        GetEntityState(entity).EnsureCanMigrate();
        InnerHost.AddMany(entity, list);
        TList.HandleTypes(new EntityAddEventSender(entity, World.Dispatcher));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void Set<TComponent>(Entity entity, in TComponent value)
    {
        World.EnsureOwnerThread();
        var state = GetEntityState(entity);
        if (state.IsTransitioning && !Descriptor.Contains<TComponent>()) ThrowCannotMigrate();
        InnerHost.Set(entity, value);
        World.Dispatcher.Send<WorldEvents.Set<TComponent>>(entity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void Remove<TComponent>(Entity entity, out bool success)
    {
        World.EnsureOwnerThread();
        var state = GetEntityState(entity);
        if (state.IsTransitioning && Descriptor.Contains<TComponent>()) ThrowCannotMigrate();
        if (ManagedHost is null && NativeHost is null) {
            InnerHost.Remove<TComponent>(entity, out success);
        }
        else {
            success = EntityIndexer<TEntity, TComponent>.Offset != -1;
            if (!success) return;
            if (ManagedHost is { } managed) managed.RemoveAt<TComponent>(entity, state.Slot);
            else NativeHost!.RemoveAt<TComponent>(entity, state.Slot);
        }
        if (success) {
            World.Dispatcher.Send<WorldEvents.Remove<TComponent>>(entity);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void RemoveMany<TList>(Entity entity)
    {
        World.EnsureOwnerThread();
        var state = GetEntityState(entity);
        if (state.IsTransitioning) {
            foreach (var component in EntityDescriptor<TList>.Components) {
                if (Descriptor.Offsets.ContainsKey(component.Type)) ThrowCannotMigrate();
            }
            return;
        }
        InnerHost.RemoveMany<TList>(entity);
        TList.HandleTypes(new ExEntityRemoveEventSender(entity, Descriptor, World.Dispatcher));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowCannotMigrate()
        => throw new InvalidOperationException("Cannot migrate an entity during release or a migration callback.");

    public void MoveIn(Entity entity, in TEntity data, IEntityHost source)
        => MoveInCore(entity, data, source);

    private void MoveInCore(Entity entity, TEntity data, IEntityHost source)
    {
        World.EnsureOwnerThread();
        var state = entity.GetCurrentState();
        state.EnsureCanMigrate();
        World.BeginHostOperation();
        Exception? operationFailure = null;
        try {
            using var move = state.BeginMove(entity);
            ObjectDisposedException.ThrowIf(IsClosed, this);
            if (!ReferenceEquals(state.Host, source) || !ReferenceEquals(source.World, World)) {
                throw new InvalidOperationException("Migration source does not own the entity or belongs to another world.");
            }
            move.EnsurePending();
            InnerHost.MoveIn(entity, data, source);
            move.EnsureAdopted(source, this);
            ObjectDisposedException.ThrowIf(IsDisposed || World.IsClosingHost(this), this);
            state.Publish(Owner, state.Slot);
            if (source is IReactiveEntityHost reactive) {
                using var changes = World.TakeIndexes(entity);
                if (!changes.IsEmpty || HasMoveInObservers) {
                    state.NotifyingMigration = true;
                    World.BeginHostCallback();
                    try {
                        PublishMove(entity, reactive, changes);
                    }
                    finally {
                        if (entity.References(state)) state.NotifyingMigration = false;
                        World.EndHostCallback(null);
                    }
                }
            }
        }
        catch (Exception error) {
            operationFailure = error;
            throw;
        }
        finally {
            World.EndHostOperation(operationFailure);
        }
    }

    public override void MoveOut(Entity entity, IEntityHost destination)
    {
        World.EnsureOwnerThread();
        var state = GetEntityState(entity);
        state.EnsureCanMigrate();
        state.ValidateDestination(entity, destination, World);
        IndexChanges changes = default;
        try {
            if (destination is IReactiveEntityHost reactive && HasMoveOutObservers) {
                state.NotifyingMigration = true;
                World.BeginHostCallback();
                Exception? failure = null;
                try {
                    PrepareMove(entity, state, reactive, ref changes);
                }
                catch (Exception error) {
                    failure = error;
                    throw;
                }
                finally {
                    if (entity.References(state)) state.NotifyingMigration = false;
                    World.EndHostCallback(failure);
                }
                state.ValidateDestination(entity, destination, World);
            }
            InnerHost.MoveOut(entity, destination);
            if (!changes.IsEmpty) World.StageIndexes(entity, changes);
        }
        catch {
            changes.Dispose();
            throw;
        }
    }

    public override Entity GetEntity(int slot) => InnerHost.GetEntity(slot);
    public ref TEntity GetRef(int slot) => ref InnerHost.GetRef(slot);
    public override ref byte GetByteRef(int slot) => ref InnerHost.GetByteRef(slot);

    public override void GetHList<THandler>(int slot, in THandler handler)
        => InnerHost.GetHList(slot, handler);

    public override object Box(int slot) => InnerHost.Box(slot);

    public override Span<Entity> UnsafeGetEntitySpan() => InnerHost.UnsafeGetEntitySpan();
}
