using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

using static Sia.WorldHostUtils;

public abstract class WorldEntityHost(World world) : IReactiveEntityHost
{
    public World World { get; } = world;
    public abstract Type EntityType { get; }
    public abstract EntityDescriptor Descriptor { get; }
    public abstract int Capacity { get; }
    public abstract int Count { get; }
    public abstract int Version { get; }
    public abstract bool IsClosed { get; }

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

    public abstract Entity Create();
    public abstract void Release(Entity entity);
    public abstract void MoveOut(Entity entity, IEntityHost destination);

    public abstract void Add<TComponent>(Entity entity, in TComponent initial);
    public abstract void AddMany<TList>(Entity entity, in TList list) where TList : struct, IHList;
    public abstract bool TryAddAll<TComponent>(ReadOnlySpan<Entity> entities, in TComponent initial);
    public abstract void Set<TComponent>(Entity entity, in TComponent value);
    public abstract void Remove<TComponent>(Entity entity, out bool success);
    public abstract void RemoveMany<TList>(Entity entity) where TList : struct, IHList;
    public abstract bool TryRemoveAll<TComponent>(ReadOnlySpan<Entity> entities);

    public abstract bool Contains(Entity entity);
    public abstract Entity GetEntity(int slot);
    public abstract ref byte GetByteRef(int slot);
    public abstract void GetHList<THandler>(int slot, in THandler handler)
        where THandler : IRefGenericHandler<IHList>;

    public abstract object Box(int slot);
    public abstract Span<Entity> UnsafeGetEntitySpan();
    public abstract bool TryGetSequentialBytes(out Span<byte> bytes);

    public abstract IEntityHost<UEntity> GetSiblingHost<UEntity>() where UEntity : struct, IHList;

    public void GetSiblingHostType<UEntity, THandler>(in THandler hostTypeHandler)
        where UEntity : struct, IHList
        where THandler : IGenericConcreteTypeHandler<IEntityHost<UEntity>>
        => throw new NotSupportedException("Cannot get concrete sibling type for world hosts");

    public abstract IEnumerator<Entity> GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private EntityMigrationHandler? _onEntityMovedOut;
    private EntityMigrationHandler? _onEntityMovedIn;
    private volatile IEntityIndex[]? _indexes;
    private Outcome<Exception> _releaseResult;

    internal bool IsDisposed { get; private set; }
    internal abstract bool IsExactArrayHost { get; }
    internal abstract bool HasFixedLayout { get; }
    internal abstract ReadOnlySpan<Entity> EntityHandles { get; }
    internal abstract bool TryCreate(Entity reserved, out Entity entity);
    private protected abstract void DisposeStorage();

    private protected bool HasCreationObservers
        => OnEntityCreated is not null || World.Dispatcher.MayHaveListeners || World.Actor is not null;
    internal bool HasMoveOutObservers
        => _indexes is not null || Volatile.Read(ref _onEntityMovedOut) is not null;
    internal bool HasMoveInObservers
        => _indexes is not null || Volatile.Read(ref _onEntityMovedIn) is not null;
    internal bool HasMigrationObservers => HasMoveOutObservers || Volatile.Read(ref _onEntityMovedIn) is not null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected EntityState GetEntityState(Entity entity)
    {
        if (World.IsGrowingEntityStorage) throw new InvalidOperationException("Cannot modify an entity host during storage growth.");
        var state = entity.GetState();
        if (!ReferenceEquals(state.Host, this)) throw new InvalidOperationException("Entity belongs to another host.");
        return state;
    }

    // Custom lists can execute user code in HandleTypes even with no listeners.
    private bool HasEntityEvents<TEntity>(EntityState state) where TEntity : struct, IHList
        => !TEntity.IsStandard || state.EventSink is not null || World.Dispatcher.MayHaveListeners || World.Actor is not null;

    private protected void PublishCreated<TEntity>(Entity entity, EntityOwner owner)
        where TEntity : struct, IHList
    {
        var state = entity.GetStateUnchecked();
        state.Publish(owner, state.Slot);
        World.Count++;
        OnEntityCreated?.Invoke(entity);
        if (!entity.IsValid || !HasEntityEvents<TEntity>(state)) return;
        World.Dispatcher.Send<WorldEvents.Add>(entity);
        if (entity.IsValid) {
            TEntity.HandleTypes(new EntityAddEventSender(entity, World.Dispatcher));
        }
    }

    private protected void Release<TEntity, TInnerHost>(Entity entity, EntityState state, TInnerHost storage)
        where TEntity : struct, IHList
        where TInnerHost : IEntityHost<TEntity>
    {
        var previousResult = _releaseResult;
        _releaseResult = Outcome<Exception>.Success;
        World.BeginHostCallback();
        Exception? failure = null;
        try {
            var dispatcher = World.Dispatcher;
            if (HasEntityEvents<TEntity>(state)) {
                try {
                    TEntity.HandleTypes(new ReleaseEventSender(this, entity));
                }
                catch (Exception error) {
                    RecordReleaseError(error);
                }
                try {
                    dispatcher.Send<WorldEvents.Remove>(entity);
                }
                catch (Exception error) {
                    RecordReleaseError(error);
                }
            }
            try {
                dispatcher.DetachEntityListeners(entity);
            }
            catch (Exception error) {
                RecordReleaseError(error);
            }

            World.Count--;
            var observers = OnEntityReleased;
            if (observers is { HasSingleTarget: true }) {
                try {
                    observers(entity);
                }
                catch (Exception error) {
                    RecordReleaseError(error);
                }
            }
            else if (observers is { }) {
                foreach (var observer in Delegate.EnumerateInvocationList(observers)) {
                    try {
                        observer(entity);
                    }
                    catch (Exception error) {
                        RecordReleaseError(error);
                    }
                }
            }
            try {
                storage.Release(entity);
            }
            catch (Exception error) {
                RecordReleaseError(error);
            }
            _releaseResult.ThrowIfFailed();
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            _releaseResult = previousResult;
            if (entity.References(state)) state.Releasing = false;
            World.EndHostCallback(failure);
        }
    }

    private void RecordReleaseError(Exception error)
        => _releaseResult = _releaseResult.Combine(Outcome<Exception>.Failure(error));

    private readonly struct ReleaseEventSender(WorldEntityHost host, Entity entity) : IGenericTypeHandler
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Handle<T>()
        {
            try {
                host.World.Dispatcher.Send<WorldEvents.Remove<T>>(entity);
            }
            catch (Exception error) {
                host.RecordReleaseError(error);
            }
        }
    }

    internal void AttachIndex(IEntityIndex index)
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

    internal void DetachIndex(IEntityIndex index)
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

    private protected bool CanTryBatch(ReadOnlySpan<Entity> entities)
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
        var dispatcher = World.Dispatcher;
        Dictionary<Entity, bool>? candidates = null;
        var result = Outcome<Exception>.Success;
        try {
            dispatcher.DetachHostListeners(this, out candidates);
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }
        result = result
            .Attempt(this, static (in host) => host.World.Count -= host.Count)
            .Attempt(this, static (in host) => host.DisposeStorage());
        if (candidates != null) {
            try {
                foreach (var (entity, member) in candidates) {
                    if (!entity.IsValid) {
                        dispatcher.DetachEntityListeners(entity);
                    }
                    else if (member && ReferenceEquals(entity.Host, this)) {
                        result = result.Attempt((dispatcher, host: this, entity), static (in item) =>
                            item.dispatcher.DetachRemainingHostMember(item.host, item.entity));
                    }
                }
            }
            finally {
                dispatcher.EndHostListenerCleanup();
            }
        }
        foreach (var observer in Delegate.EnumerateInvocationList(OnDisposed)) {
            result = result.Attempt((observer, host: this), static (in item) => item.observer(item.host));
        }
        result.ThrowIfFailed();
    }
}

public sealed class WorldEntityHost<TEntity, TInnerHost> : WorldEntityHost, IEntityHost<TEntity>
    where TEntity : struct, IHList
    where TInnerHost : IEntityHost<TEntity>, new()
{
    public TInnerHost InnerHost { get; }
    public override Type EntityType => InnerHost.EntityType;
    public override EntityDescriptor Descriptor => InnerHost.Descriptor;
    public override int Capacity => InnerHost.Capacity;
    public override int Count => InnerHost.Count;
    public override int Version => InnerHost.Version;
    public override bool IsClosed => IsDisposed || InnerHost.IsClosed || World.IsClosingHost(this);

    internal EntityOwner Owner { get; }
    internal ArrayEntityHost<TEntity>? ManagedHost { get; }
    internal UnmanagedArrayEntityHost<TEntity>? NativeHost { get; }

    internal override bool IsExactArrayHost => ManagedHost is not null;
    internal override bool HasFixedLayout => ManagedHost is not null || NativeHost is not null;

    internal override ReadOnlySpan<Entity> EntityHandles
        => ManagedHost is { } managed ? managed.EntityHandles
            : NativeHost is { } native ? native.EntityHandles : UnsafeGetEntitySpan();

    private PendingReleases? _pendingReleases;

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

    public WorldEntityHost(World world, TInnerHost innerHost) : base(world)
    {
        innerHost.OnInitialize(world);
        InnerHost = innerHost;
        ManagedHost = ExactHost<ArrayEntityHost<TEntity>>(innerHost);
        NativeHost = ExactHost<UnmanagedArrayEntityHost<TEntity>>(innerHost);
        Owner = EntityOwner.Bind(this);
    }

    private static THost? ExactHost<THost>(TInnerHost inner) where THost : class, IEntityHost<TEntity>
        => typeof(TInnerHost) == typeof(THost) && inner.GetType() == typeof(THost)
            ? Unsafe.As<THost>(inner) : null;

    public override Entity Create() => Create(default!);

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override void AddMany<TList>(Entity entity, in TList list)
    {
        World.EnsureOwnerThread();
        GetEntityState(entity).EnsureCanMigrate();
        InnerHost.AddMany(entity, list);
        TList.HandleTypes(new EntityAddEventSender(entity, World.Dispatcher));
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowCannotMigrate()
        => throw new InvalidOperationException("Cannot migrate an entity during release or a migration callback.");

    public override bool Contains(Entity entity) => InnerHost.Contains(entity);
    public override Entity GetEntity(int slot) => InnerHost.GetEntity(slot);
    public ref TEntity GetRef(int slot) => ref InnerHost.GetRef(slot);
    public override ref byte GetByteRef(int slot) => ref InnerHost.GetByteRef(slot);

    public override void GetHList<THandler>(int slot, in THandler handler)
        => InnerHost.GetHList(slot, handler);

    public override object Box(int slot) => InnerHost.Box(slot);

    public override Span<Entity> UnsafeGetEntitySpan() => InnerHost.UnsafeGetEntitySpan();
    public override bool TryGetSequentialBytes(out Span<byte> bytes)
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

#pragma warning disable CS8500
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

    private readonly unsafe struct SiblingInnerHostGetter<UEntity>(World world, IEntityHost<UEntity>* host)
        : IGenericConcreteTypeHandler<IEntityHost<UEntity>>
        where UEntity : struct, IHList
    {
        public void Handle<UInnerHost>()
            where UInnerHost : IEntityHost<UEntity>, new()
            => *host = world.AcquireHost<UEntity, UInnerHost>();
    }
#pragma warning restore CS8500

    public override IEnumerator<Entity> GetEnumerator() => InnerHost.GetEnumerator();

    private protected override void DisposeStorage() => InnerHost.Dispose();
}
