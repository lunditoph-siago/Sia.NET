using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

using static Sia.WorldHostUtils;

internal interface IWorldEntityHost : IReactiveEntityHost
{
    bool IsExactArrayHost { get; }
    bool HasFixedLayout { get; }
    bool HasMigrationObservers { get; }
    ReadOnlySpan<Entity> EntityHandles { get; }
    bool TryCreate(Entity reserved, out Entity entity);
    void AttachIndex(IEntityIndex index);
    void DetachIndex(IEntityIndex index);
}

public sealed class WorldEntityHost<TEntity, TInnerHost> : IWorldEntityHost, IEntityHost<TEntity>
    where TEntity : struct, IHList
    where TInnerHost : IEntityHost<TEntity>, new()
{
    public World World { get; }
    public TInnerHost InnerHost { get; }
    public Type EntityType => InnerHost.EntityType;
    public EntityDescriptor Descriptor => InnerHost.Descriptor;
    public int Capacity => InnerHost.Capacity;
    public int Count => InnerHost.Count;
    public int Version => InnerHost.Version;
    public bool IsClosed => IsDisposed || InnerHost.IsClosed || World.IsClosingHost(this);

    public event EntityHandler? OnEntityCreated;
    public event EntityHandler? OnEntityReleased;

    public event EntityMigrationHandler? OnEntityMovedOut {
        add => World.UpdateBatchObservers(ref _onEntityMovedOut, value, add: true);
        remove => World.UpdateBatchObservers(ref _onEntityMovedOut, value, add: false);
    }

    public event EntityMigrationHandler? OnEntityMovedIn {
        add => World.UpdateBatchObservers(ref _onEntityMovedIn, value, add: true);
        remove => World.UpdateBatchObservers(ref _onEntityMovedIn, value, add: false);
    }

    public event Action<IEntityHost>? OnDisposed;

    private EntityMigrationHandler? _onEntityMovedOut;
    private EntityMigrationHandler? _onEntityMovedIn;
    private volatile IEntityIndex[]? _indexes;
    private PendingReleases? _pendingReleases;

    internal bool IsDisposed { get; private set; }
    internal EntityOwner Owner { get; }
    internal ArrayEntityHost<TEntity>? ManagedHost { get; }
    internal UnmanagedArrayEntityHost<TEntity>? NativeHost { get; }

    bool IWorldEntityHost.IsExactArrayHost => ManagedHost is not null;
    bool IWorldEntityHost.HasFixedLayout => ManagedHost is not null || NativeHost is not null;

    ReadOnlySpan<Entity> IWorldEntityHost.EntityHandles
        => ManagedHost is { } managed ? managed.EntityHandles
            : NativeHost is { } native ? native.EntityHandles : UnsafeGetEntitySpan();

    private bool HasCreationObservers
        => OnEntityCreated is not null || World.Dispatcher.MayHaveListeners || World.Actor is not null;
    internal bool HasMoveOutObservers
        => _indexes is not null || Volatile.Read(ref _onEntityMovedOut) is not null;
    internal bool HasMoveInObservers
        => _indexes is not null || Volatile.Read(ref _onEntityMovedIn) is not null;
    internal bool HasMigrationObservers => HasMoveOutObservers || Volatile.Read(ref _onEntityMovedIn) is not null;
    bool IWorldEntityHost.HasMigrationObservers => HasMigrationObservers;

    public WorldEntityHost(World world)
    {
        World = world;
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

    public WorldEntityHost(World world, TInnerHost innerHost)
    {
        World = world;
        innerHost.OnInitialize(world);
        InnerHost = innerHost;
        ManagedHost = ExactHost<ArrayEntityHost<TEntity>>(innerHost);
        NativeHost = ExactHost<UnmanagedArrayEntityHost<TEntity>>(innerHost);
        Owner = EntityOwner.Bind(this);
    }

    private static THost? ExactHost<THost>(TInnerHost inner) where THost : class, IEntityHost<TEntity>
        => typeof(TInnerHost) == typeof(THost) && inner.GetType() == typeof(THost)
            ? Unsafe.As<THost>(inner) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EntityState GetEntityState(Entity entity)
    {
        if (World.IsGrowingEntityStorage) throw new InvalidOperationException("Cannot modify an entity host during storage growth.");
        var state = entity.GetState();
        if (!ReferenceEquals(state.Host, this)) throw new InvalidOperationException("Entity belongs to another host.");
        return state;
    }

    // Custom lists can execute user code in HandleTypes even with no listeners.
    private bool HasEntityEvents(EntityState state)
        => !TEntity.IsStandard || state.EventSink is not null || World.Dispatcher.MayHaveListeners || World.Actor is not null;


    public Entity Create() => Create(default!);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity Create(in TEntity initial) => Create(initial, out _);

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
                PublishCreated(entity);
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

    bool IWorldEntityHost.TryCreate(Entity reserved, out Entity entity)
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
            PublishCreated(reserved);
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

    private void PublishCreated(Entity entity)
    {
        var state = entity.GetStateUnchecked();
        state.Publish(Owner, state.Slot);
        World.Count++;
        OnEntityCreated?.Invoke(entity);
        if (!entity.IsValid || !HasEntityEvents(state)) return;
        World.Dispatcher.Send<WorldEvents.Add>(entity);
        if (entity.IsValid) {
            TEntity.HandleTypes(new EntityAddEventSender(entity, World.Dispatcher));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Release(Entity entity)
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
        Release(entity, state);
    }

    private void Release(Entity entity, EntityState state)
    {
        var result = Outcome<Exception>.Success;
        var dispatcher = World.Dispatcher;
        var sender = new ReleaseEventSender(dispatcher, entity, ref result);
        World.BeginHostCallback();
        Exception? failure = null;
        try {
            if (HasEntityEvents(state)) {
                try {
                    TEntity.HandleTypes(sender);
                }
                catch (Exception error) {
                    sender.Record(error);
                }
                try {
                    dispatcher.Send<WorldEvents.Remove>(entity);
                }
                catch (Exception error) {
                    sender.Record(error);
                }
            }
            try {
                dispatcher.DetachEntityListeners(entity);
            }
            catch (Exception error) {
                sender.Record(error);
            }

            World.Count--;
            var observers = OnEntityReleased;
            if (observers is { HasSingleTarget: true }) {
                try {
                    observers(entity);
                }
                catch (Exception error) {
                    sender.Record(error);
                }
            }
            else if (observers is { }) {
                foreach (var observer in Delegate.EnumerateInvocationList(observers)) {
                    try {
                        observer(entity);
                    }
                    catch (Exception error) {
                        sender.Record(error);
                    }
                }
            }
            try {
                InnerHost.Release(entity);
            }
            catch (Exception error) {
                sender.Record(error);
            }
            result.ThrowIfFailed();
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            if (entity.References(state)) state.Releasing = false;
            World.EndHostCallback(failure);
        }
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
        Release(entity, state);
    }

    public void MoveOut(Entity entity, IEntityHost destination)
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

    void IWorldEntityHost.AttachIndex(IEntityIndex index)
    {
        lock (World.HostState) {
            if (_indexes is { } indexes) {
                _indexes = [.. indexes, index];
            }
            else {
                _indexes = [index];
                ImmutableInterlocked.Update(ref OnEntityCreated,
                    static (handlers, first) => first + handlers, (EntityHandler)IndexCreated);
                ImmutableInterlocked.Update(ref OnEntityReleased,
                    static (handlers, first) => first + handlers, (EntityHandler)IndexReleased);
            }
            World.InvalidateBatchObservers();
        }
    }

    void IWorldEntityHost.DetachIndex(IEntityIndex index)
    {
        lock (World.HostState) {
            if (_indexes is not { } indexes) return;
            var position = Array.IndexOf(indexes, index);
            if (position < 0) return;
            if (indexes.Length == 1) {
                OnEntityCreated -= IndexCreated;
                OnEntityReleased -= IndexReleased;
                _indexes = null;
            }
            else {
                _indexes = [.. indexes.AsSpan(0, position), .. indexes.AsSpan(position + 1)];
            }
            World.InvalidateBatchObservers();
        }
    }

    private void IndexCreated(Entity entity)
    {
        if (_indexes is { } indexes) default(IndexChanges).Publish<IndexChanges.Add>(entity, indexes);
    }

    private void IndexReleased(Entity entity)
    {
        if (_indexes is { } indexes) default(IndexChanges).Publish<IndexChanges.Release>(entity, indexes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void PrepareMove(Entity entity, EntityState state, IReactiveEntityHost destination, ref IndexChanges changes)
    {
        if (Volatile.Read(ref _onEntityMovedOut) is { } observer) {
            observer(entity, destination);
            if (!entity.References(state) || !ReferenceEquals(state.Host, this)) {
                throw new InvalidOperationException("Entity changed its host during its migration callback.");
            }
        }
        if (_indexes is { } indexes) changes.Prepare(entity, destination, indexes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void PublishMove(Entity entity, IReactiveEntityHost source, scoped in IndexChanges changes)
    {
        changes.Publish<IndexChanges.Add>(entity, _indexes ?? [], source);
        Volatile.Read(ref _onEntityMovedIn)?.Invoke(entity, source);
    }

    private bool CanTryBatch(ReadOnlySpan<Entity> entities)
    {
        if (entities.IsEmpty) return false;
        World.EnsureOwnerThread();
        if (!World.Dispatcher.HasNoUntypedListeners) return false;
        if (IsClosed || !World.HasNoBatchObservers()) return false;
        foreach (var entity in entities) {
            if (!ReferenceEquals(entity.Host, this)) return false;
            var state = entity.GetStateUnchecked();
            if (state.IsTransitioning || state.EventSink is not null) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add<TComponent>(Entity entity, in TComponent initial)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddMany<TList>(Entity entity, in TList list) where TList : struct, IHList
    {
        World.EnsureOwnerThread();
        GetEntityState(entity).EnsureCanMigrate();
        InnerHost.AddMany(entity, list);
        TList.HandleTypes(new EntityAddEventSender(entity, World.Dispatcher));
    }

    public bool TryAddAll<TComponent>(ReadOnlySpan<Entity> entities, in TComponent initial)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set<TComponent>(Entity entity, in TComponent value)
    {
        World.EnsureOwnerThread();
        var state = GetEntityState(entity);
        if (state.IsTransitioning && !Descriptor.Contains<TComponent>()) ThrowCannotMigrate();
        InnerHost.Set(entity, value);
        World.Dispatcher.Send<WorldEvents.Set<TComponent>>(entity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Remove<TComponent>(Entity entity, out bool success)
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
    public void RemoveMany<TList>(Entity entity) where TList : struct, IHList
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

    public bool TryRemoveAll<TComponent>(ReadOnlySpan<Entity> entities)
    {
        if (ManagedHost is not null) return new EntityBatch(this, entities).TryRemove<TComponent>();
        if (entities.Length == 1 && InnerHost is BufferEntityHost<TEntity, ArrayBuffer<TEntity>> small
            && InnerHost.GetType() == typeof(TInnerHost) && small.UsesDefaultBatchRemove<TInnerHost>()) return false;
        if (!World.Dispatcher.HasNoTypedListeners<WorldEvents.Remove<TComponent>>() || !CanTryBatch(entities)) return false;
        if (InnerHost is BufferEntityHost<TEntity, ArrayBuffer<TEntity>> buffer
            && buffer.TryAutoBatchRemove<TComponent, TInnerHost>(this, entities)) return true;
        return InnerHost.TryRemoveAll<TComponent>(entities);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowCannotMigrate()
        => throw new InvalidOperationException("Cannot migrate an entity during release or a migration callback.");

    public bool Contains(Entity entity) => InnerHost.Contains(entity);
    public Entity GetEntity(int slot) => InnerHost.GetEntity(slot);
    public ref TEntity GetRef(int slot) => ref InnerHost.GetRef(slot);
    public ref byte GetByteRef(int slot) => ref InnerHost.GetByteRef(slot);

    public void GetHList<THandler>(int slot, in THandler handler)
        where THandler : IRefGenericHandler<IHList>
        => InnerHost.GetHList(slot, handler);

    public object Box(int slot) => InnerHost.Box(slot);

    public Span<Entity> UnsafeGetEntitySpan() => InnerHost.UnsafeGetEntitySpan();
    public bool TryGetSequentialBytes(out Span<byte> bytes)
        => InnerHost.TryGetSequentialBytes(out bytes);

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

    public IEntityHost<UEntity> GetSiblingHost<UEntity>() where UEntity : struct, IHList
    {
        if (ManagedHost is not null) {
            return World.AcquireHost<UEntity, ArrayEntityHost<UEntity>>();
        }
        if (NativeHost is not null) {
            return World.AcquireHost<UEntity, UnmanagedArrayEntityHost<UEntity>>();
        }
        return InnerHost.GetSiblingHost<UEntity>();
    }

    public IEnumerator<Entity> GetEnumerator() => InnerHost.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        if (IsDisposed) return;
        if (!World.IsDisposed && World.Actor is not { IsCompleted: true }) {
            World.EnsureOwnerThread();
        }
        if (World.HostCallbackDepth != 0 || World.Dispatcher.IsSending) {
            throw new InvalidOperationException("Cannot remove a host during entity callbacks or event dispatch.");
        }
        IsDisposed = true;
        WorldHostUtils.Dispose(this, InnerHost, ref OnDisposed);
    }
}
