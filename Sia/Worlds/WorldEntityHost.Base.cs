using System.Collections;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Sia;

using static Sia.WorldHostUtils;

public abstract class WorldEntityHost : IReactiveEntityHost
{
    private protected WorldEntityHost(World world) => World = world;

    public World World { get; }
    public abstract Type EntityType { get; }
    public abstract EntityDescriptor Descriptor { get; }
    public abstract int Capacity { get; }
    public abstract int Count { get; }
    public abstract int Version { get; }
    public abstract bool IsClosed { get; }
    internal bool IsDisposed { get; private set; }

    internal abstract bool IsExactArrayHost { get; }
    internal abstract bool HasFixedLayout { get; }
    internal abstract ReadOnlySpan<Entity> EntityHandles { get; }

    public abstract Entity Create();
    public abstract void Release(Entity entity);
    public abstract void MoveOut(Entity entity, IEntityHost destination);
    public abstract bool Contains(Entity entity);
    public abstract Entity GetEntity(int slot);
    public abstract ref byte GetByteRef(int slot);
    public abstract void GetHList<THandler>(int slot, in THandler handler)
        where THandler : IRefGenericHandler<IHList>;

    public abstract void Add<TComponent>(Entity entity, in TComponent initial);
    public abstract bool TryAddAll<TComponent>(ReadOnlySpan<Entity> entities, in TComponent initial);
    public abstract void AddMany<TList>(Entity entity, in TList list) where TList : struct, IHList;
    public abstract void Set<TComponent>(Entity entity, in TComponent value);
    public abstract void Remove<TComponent>(Entity entity, out bool success);
    public abstract bool TryRemoveAll<TComponent>(ReadOnlySpan<Entity> entities);
    public abstract void RemoveMany<TList>(Entity entity) where TList : struct, IHList;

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

    internal abstract bool TryCreate(Entity reserved, out Entity entity);
    private protected abstract void DisposeStorage();

    public event EntityHandler? OnEntityCreated;
    public event EntityHandler? OnEntityReleased;
    private EntityMigrationHandler? _onEntityMovedOut;
    private volatile IEntityIndex[]? _indexes;
    private EntityMigrationHandler? _onEntityMovedIn;
    private Outcome<Exception> _releaseResult;

    public event EntityMigrationHandler? OnEntityMovedOut {
        add => World.UpdateBatchObservers(ref _onEntityMovedOut, value, add: true);
        remove => World.UpdateBatchObservers(ref _onEntityMovedOut, value, add: false);
    }
    public event EntityMigrationHandler? OnEntityMovedIn {
        add => World.UpdateBatchObservers(ref _onEntityMovedIn, value, add: true);
        remove => World.UpdateBatchObservers(ref _onEntityMovedIn, value, add: false);
    }
    public event Action<IEntityHost>? OnDisposed;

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

    internal bool HasMoveOutObservers
        => _indexes is not null || Volatile.Read(ref _onEntityMovedOut) is not null;
    internal bool HasMoveInObservers
        => _indexes is not null || Volatile.Read(ref _onEntityMovedIn) is not null;
    internal bool HasMigrationObservers => HasMoveOutObservers || Volatile.Read(ref _onEntityMovedIn) is not null;

    private protected bool HasCreationObservers
        => OnEntityCreated is not null || World.Dispatcher.MayHaveListeners || World.Actor is not null;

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected EntityState GetEntityState(Entity entity)
    {
        if (World.IsGrowingEntityStorage) throw new InvalidOperationException("Cannot modify an entity host during storage growth.");
        var state = entity.GetState();
        if (!ReferenceEquals(state.Host, this)) throw new InvalidOperationException("Entity belongs to another host.");
        return state;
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
