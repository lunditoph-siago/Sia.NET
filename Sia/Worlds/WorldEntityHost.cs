using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

using static Sia.WorldHostUtils;

public interface IWorldEntityHost : IReactiveEntityHost
{
    public new World World { get; }
    internal int RegistrationIndex { get; set; }
    public bool IsDisposed { get; }
    public bool HasForeignStorage { get; }
    public bool HasMigrationObservers { get; }
    internal void AfterRelease(Entity entity, Action callback);
    internal bool HasCreationObserversExcept(IEntityIndex index);
    internal void Publish(Entity entity);
}

internal interface IWorldEntityHost<TEntity> : IWorldEntityHost where TEntity : struct, IHList
{
    public bool CreatingRow { get; }
    public void AcceptRow(Entity entity);
    public Entity CreateFromStorage(in TEntity initial);
    public void ReleaseFromStorage(Entity entity);
    public void MoveOutFromStorage(Entity entity, IEntityHost destination);
    public void MoveInFromStorage(Entity entity, in TEntity data, IEntityHost source);
}

internal interface IEntityRowSource
{
    public IEntityRows? FixedRows { get; }
    public IEntityRows? BatchRows { get; }
}

internal interface IRowReceiver
{
    void Receive<TEntity>(Entity entity, scoped in TEntity row) where TEntity : struct, IHList;
}

internal interface IDeserializingEntityHost
{
    public void Restore<TBlock>(scoped ref TBlock block) where TBlock : struct, IBlock, allows ref struct;
    public void Publish(ReadOnlySpan<Entity> entities, ref int notified);
    public void Discard(Entity entity);

    public interface IBlock
    {
        public void Create<TEntity, TInnerHost>(WorldEntityHost<TEntity, TInnerHost> host)
            where TEntity : struct, IHList
            where TInnerHost : notnull, IEntityHost<TEntity>, new();
    }
}

public sealed partial class WorldEntityHost<TEntity, TInnerHost>
    : IEntityHost<TEntity>, IWorldEntityHost<TEntity>, IEntityRowSource, IIndexedEntityHost, IDeserializingEntityHost
    where TEntity : struct, IHList
    where TInnerHost : notnull, IEntityHost<TEntity>, new()
{
    public World World { get; }
    public TInnerHost InnerHost { get; }
    public Type EntityType => InnerHost.EntityType;
    public EntityDescriptor Descriptor => ManagedHost is { } managed ? managed.Descriptor : InnerHost.Descriptor;
    public int Capacity => InnerHost.Capacity;
    public int Count => ManagedHost is { } managed ? managed.Storage.Count : InnerHost.Count;
    public int Version => InnerHost.Version;
    public bool IsClosed => IsDisposed
        || (ManagedHost is { } managed ? managed.IsClosed : InnerHost.IsClosed)
        || World.IsClosingHost(this);

    public event EntityHandler? OnEntityCreated;
    public event EntityHandler? OnEntityReleased;

    public event EntityMigrationHandler? OnEntityMovedOut {
        add => World.UpdateBatchObservers(ref Owner.MovedOut, value, add: true);
        remove => World.UpdateBatchObservers(ref Owner.MovedOut, value, add: false);
    }

    public event EntityMigrationHandler? OnEntityMovedIn {
        add => World.UpdateBatchObservers(ref Owner.MovedIn, value, add: true);
        remove => World.UpdateBatchObservers(ref Owner.MovedIn, value, add: false);
    }

    public event Action<IEntityHost>? OnDisposed;

    private PendingReleases? _pendingReleases;
    private bool _creatingRow;
    private Entity _acceptedRow;

    public bool IsDisposed { get; private set; }
    bool IWorldEntityHost<TEntity>.CreatingRow => _creatingRow;
    void IWorldEntityHost<TEntity>.AcceptRow(Entity entity)
    {
        _acceptedRow = entity;
        _creatingRow = false;
    }
    int IWorldEntityHost.RegistrationIndex { get; set; } = -1;

    public bool HasForeignStorage
        => (ManagedHost?.World ?? NativeHost?.World) is { } owner
            ? !ReferenceEquals(owner, World)
            : HasForeignOwner(InnerHost, World);

    private static bool HasForeignOwner(TInnerHost innerHost, World world)
        => (innerHost is IEntityRows { World: { } storage } && !ReferenceEquals(storage, world))
            || (innerHost.World is { } owner && !ReferenceEquals(owner, world));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ValidateDestination(World source, bool storageClosed)
    {
        if (!ReferenceEquals(World, source) || HasForeignStorage) {
            throw new InvalidOperationException("Migration destination belongs to another world.");
        }
        ObjectDisposedException.ThrowIf(IsDisposed || storageClosed || World.IsClosingHost(this), this);
    }

    internal WorldEntityOwner Owner { get; }
    public ArrayEntityHost<TEntity>? ManagedHost { get; }
    public UnmanagedArrayEntityHost<TEntity>? NativeHost { get; }

    private bool HasCreationObservers
        => OnEntityCreated is not null || World.Dispatcher.MayHaveReferenceListeners || World.Actor is not null;

    public bool HasMigrationObservers => Owner.HasMoveOutObservers || Volatile.Read(ref Owner.MovedIn) is not null;

    IEntityRows? IEntityRowSource.FixedRows => (IEntityRows?)ManagedHost ?? NativeHost;
    IEntityRows? IEntityRowSource.BatchRows => ManagedHost;

    public WorldEntityHost(World world) : this(world, new TInnerHost(), created: true) {}

    public WorldEntityHost(World world, TInnerHost innerHost) : this(world, innerHost, created: false) {}

    private WorldEntityHost(World world, TInnerHost innerHost, bool created)
    {
        World = world;
        Claim(innerHost, this, nameof(innerHost));
        try {
            if (!created && HasForeignOwner(innerHost, world)) {
                throw new ArgumentException("The inner host belongs to another world.", nameof(innerHost));
            }
            innerHost.OnInitialize(world);
            InnerHost = innerHost;
            ManagedHost = ExactHost<ArrayEntityHost<TEntity>>(innerHost);
            NativeHost = ExactHost<UnmanagedArrayEntityHost<TEntity>>(innerHost);
            Owner = WorldEntityOwner.Bind(this);
        }
        catch (Exception error) {
            IsDisposed = true;
            var failure = Outcome<Exception>.Failure(error);
            if (created) failure = failure.Attempt(innerHost.Dispose);
            Relinquish(innerHost);
            failure.ThrowFailure();
        }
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
        if (state.Publication is EntityState.PublicationStatus.Creating or EntityState.PublicationStatus.Queued) {
            Publish(entity);
            if (entity.Host != this) EntityState.ThrowMigrationChanged();
        }
        return state;
    }

    // WorldEvents are reference types. Custom lists can still run user code in HandleTypes.
    private bool HasEntityEvents(EntityState state)
        => state.EventSink is not null || World.Dispatcher.MayHaveReferenceListeners || World.Actor is not null;

    internal bool TrySetUnobserved<T>(Entity entity, in T value)
    {
        var state = GetEntityState(entity);
        if (ManagedHost is not { } managed || state.IsTransitioning || state.Move != EntityState.MoveStatus.None
            || HasEntityEvents(state) || World.FindComponentIndex<T>() != null) return false;
        ComponentOffset<T> offset = EntityIndexer<TEntity, T>.Offset;
        if (offset.Value == -1) return false;
        offset.Get(ref managed.Storage.GetOwnedRef(state.Slot)) = value;
        return true;
    }

    public Entity Create() => Create(default);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity Create(in TEntity initial) => Create(initial, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity Create(in TEntity initial, out Entity acquired)
        => Create(initial, out acquired, fromStorage: false);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Entity CreateClaimed(in TEntity initial, out Entity acquired)
        => Create(initial, out acquired, fromStorage: false, claim: true);

    Entity IWorldEntityHost<TEntity>.CreateFromStorage(in TEntity initial)
        => Create(initial, out _, fromStorage: true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity Create(in TEntity initial, out Entity acquired, bool fromStorage, bool notify = true, bool claim = false)
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        var value = initial;
        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (HasForeignStorage) ThrowForeignStorage();
        if (ManagedHost is { } managed && TEntity.IsStandard && managed.TryReserveRowWithinCapacity(out var slot)) {
            var entity = managed.AddRowWithinCapacity(World.EntityStates.Rent(), value, slot, Owner);
            acquired = entity;
            if (claim) entity.GetStateUnchecked().IsClaimed = true;
            World.Count++;
            if (!notify) entity.GetStateUnchecked().Publication = EntityState.PublicationStatus.Staged;
            else if (HasCreationObservers) NotifyRow(entity);
            return entity;
        }
        return CreateAndNotify(value, out acquired, fromStorage, notify, claim);

        void NotifyRow(Entity entity)
        {
            World.BeginHostOperation();
            Exception? failure = null;
            try {
                NotifyCreated(entity);
            }
            catch (Exception error) {
                failure = error;
                throw;
            }
            finally {
                World.EndHostOperation(failure);
            }
        }

        Entity CreateAndNotify(in TEntity value, out Entity acquired, bool fromStorage, bool notify, bool claim)
        {
            World.BeginHostOperation();
            Exception? failure = null;
            try {
                Entity pending = default;
                Exception? admissionFailure = null;
                var entity = fromStorage || ManagedHost is not null || NativeHost is not null
                    ? ((IEntityRows<TEntity>)InnerHost).CreateRow(value)
                    : CreateThroughOverride(value, out pending, out admissionFailure);
                acquired = entity;
                if (claim) entity.GetStateUnchecked().IsClaimed = true;
                try {
                    if (pending == default) PublishCreated(entity, notify);
                    else if (ReferenceEquals(pending.Host, InnerHost)) PublishCreated(pending, notify);
                }
                catch (Exception error) when (admissionFailure is not null) {
                    throw new AggregateException(admissionFailure, error);
                }
                if (admissionFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(admissionFailure);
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

    private Entity CreateThroughOverride(in TEntity value, out Entity pending, out Exception? failure)
    {
        var previous = _creatingRow;
        var previousRow = _acceptedRow;
        _creatingRow = true;
        _acceptedRow = default;
        failure = null;
        World.BeginHostCallback();
        try {
            return InnerHost.Create(value);
        }
        catch (Exception error) when (ReferenceEquals(_acceptedRow.Host, InnerHost)) {
            failure = error;
            return _acceptedRow;
        }
        finally {
            pending = _acceptedRow;
            _creatingRow = previous;
            _acceptedRow = previousRow;
            World.EndHostCallback(failure);
        }
    }

    private readonly struct Unowned : IRowReceiver
    {
        public void Receive<T>(Entity entity, scoped in T row) where T : struct, IHList {}
    }

    public void CreateMany(scoped ReadOnlySpan<TEntity> rows)
    {
        if (rows.IsEmpty) return;
        var unowned = default(Unowned);
        if (TryCreateMany(rows, ref unowned)) return;
        if (InnerHost is BufferEntityHost<TEntity, UnmanagedArrayBuffer<TEntity>> native
            && rows.Overlaps(native.Storage.AsSpan())) {
            rows = rows.ToArray();
        }
        foreach (ref readonly var row in rows) Create(row);
    }

    internal bool TryCreateMany<TReceiver>(scoped ReadOnlySpan<TEntity> rows, scoped ref TReceiver receiver)
        where TReceiver : struct, IRowReceiver, allows ref struct
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (HasForeignStorage) ThrowForeignStorage();
        if (ManagedHost is { } managed && TEntity.IsStandard && !HasCreationObservers) {
            World.BeginHostOperation();
            Exception? failure = null;
            try {
                managed.EnsureRowCapacity(checked(managed.Count + rows.Length));
                if (!HasCreationObservers) {
                    foreach (ref readonly var row in rows) {
                        var entity = managed.AddRowWithinCapacity(World.EntityStates.Rent(), row, managed.Count, Owner);
                        World.Count++;
                        receiver.Receive(entity, row);
                    }
                    return true;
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
        return false;
    }

    internal void CreateOwned<TReceiver>(TEntity row, scoped ref TReceiver receiver)
        where TReceiver : struct, IRowReceiver, allows ref struct
    {
        World.BeginHostOperation();
        Exception? failure = null;
        try {
            StageRow(out var entity, row);
            receiver.Receive(entity, row);
            Publish(entity);
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            World.EndHostOperation(failure);
        }
    }

    void IDeserializingEntityHost.Restore<TBlock>(scoped ref TBlock block)
        => block.Create(this);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void StageRow(out Entity entity, in TEntity initial = default)
        => Create(initial, out entity, fromStorage: false, notify: false);

    internal bool TryCreateReserved(Entity reserved, out Entity entity)
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (HasForeignStorage) ThrowForeignStorage();
        World.BeginHostOperation();
        Exception? failure = null;
        try {
            if (ManagedHost is { } managed) {
                managed.CreateReserved(reserved);
            }
            else if (NativeHost is { } native) {
                native.CreateReserved(reserved);
            }
            else {
                entity = default;
                return false;
            }
            entity = reserved;
            PublishCreated(reserved, notify: false);
            return true;
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            World.EndHostOperation(failure);
        }
    }

    private void PublishCreated(Entity entity, bool notify)
    {
        var state = entity.GetStateUnchecked();
        state.Publish(Owner, state.Slot);
        World.Count++;
        if (notify) NotifyCreated(entity);
        else state.Publication = EntityState.PublicationStatus.Staged;
    }

    void IDeserializingEntityHost.Publish(ReadOnlySpan<Entity> entities, ref int notified)
    {
        foreach (var entity in entities) {
            if (entity.Host != this) throw new InvalidOperationException("The imported entity changed its host.");
            notified++;
            var state = entity.GetStateUnchecked();
            state.Publication = EntityState.PublicationStatus.Published;
            if (TEntity.IsStandard && OnEntityCreated == null && !HasEntityEvents(state)) continue;
            NotifyCreated(entity);
            if (entity.Host != this) throw new InvalidOperationException("A creation callback changed the imported entity.");
        }
    }

    void IDeserializingEntityHost.Discard(Entity entity)
    {
        var state = GetEntityState(entity);
        state.Release = EntityState.ReleaseStatus.Removing;
        try {
            InnerHost.Release(entity);
            if (entity.IsValid) throw new InvalidOperationException("The storage did not release its row.");
        }
        finally {
            if (entity.References(state)) state.Release = EntityState.ReleaseStatus.None;
            if (!entity.IsValid) {
                World.Count--;
                World.Dispatcher.DetachEntityListeners(entity);
            }
        }
    }

    bool IWorldEntityHost.HasCreationObserversExcept(IEntityIndex index)
        => Owner.Indexes is not [var attached] || attached != index || OnEntityCreated is not { HasSingleTarget: true }
            || World.Dispatcher.MayHaveReferenceListeners || World.Actor is not null;

    void IWorldEntityHost.Publish(Entity entity) => Publish(entity);

    private void Publish(Entity entity)
    {
        var state = entity.GetStateUnchecked();
        state.Publication = state.Publication == EntityState.PublicationStatus.Creating
            ? EntityState.PublicationStatus.Provisional : EntityState.PublicationStatus.Published;
        NotifyCreated(entity);
    }

    private void NotifyCreated(Entity entity)
    {
        var state = entity.GetStateUnchecked();
        if (OnEntityCreated is { } observers) {
            if (observers.HasSingleTarget) observers(entity);
            else WorldEntityOwner.NotifyCreated(entity, observers);
        }
        if (!entity.IsValid || (TEntity.IsStandard && !HasEntityEvents(state))) return;
        World.Dispatcher.Send<WorldEvents.Add>(entity);
        if (entity.IsValid) {
            TEntity.HandleTypes(new AddEventSender(entity, World.Dispatcher));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Release(Entity entity) => RequestRelease(entity, fromStorage: false);

    void IWorldEntityHost<TEntity>.ReleaseFromStorage(Entity entity) => RequestRelease(entity, fromStorage: true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RequestRelease(Entity entity, bool fromStorage)
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        var state = GetEntityState(entity);
        if (state.Publication == EntityState.PublicationStatus.Staged) EntityState.ThrowUnpublished();
        if (state.NotifyingMigration) {
            throw new InvalidOperationException("Cannot release an entity during a migration callback.");
        }
        if (state.Releasing) {
            if (fromStorage && state.Release == EntityState.ReleaseStatus.Authorizing) {
                Release(entity, state, fromStorage: true);
            }
            return;
        }
        if (World.Dispatcher.IsSending) {
            DeferRelease(entity, fromStorage);
            state.Release = EntityState.ReleaseStatus.Pending;
            return;
        }
        if (ManagedHost is { } managed && TEntity.IsStandard && OnEntityReleased == null
            && !state.HasPendingListenerCleanup && !HasEntityEvents(state)) {
            managed.ReleaseRow(state);
            World.Count--;
            World.FlushHostReleases();
            return;
        }
        Release(entity, state, fromStorage);
    }

    private void Release(Entity entity, EntityState state, bool fromStorage)
    {
        Exception? failure = null;
        var result = Outcome<Exception>.Success;
        var sender = new ReleaseEventSender(entity, World.Dispatcher, ref result);
        World.BeginHostCallback();
        try {
            var customStorage = ManagedHost is null && NativeHost is null;
            if (customStorage && !fromStorage && InnerHost is IEntityRows<TEntity>) {
                state.Release = EntityState.ReleaseStatus.Authorizing;
                InnerHost.Release(entity);
                if (entity.IsValid) throw new InvalidOperationException("The storage did not release its row.");
                return;
            }

            state.Release = EntityState.ReleaseStatus.Pending;
            var hasEvents = !TEntity.IsStandard || HasEntityEvents(state);
            if (hasEvents) {
                sender.Send<TEntity>();
                if (!customStorage) sender.Detach();
            }

            if (customStorage && Owner.HasIndexes) {
                ReleaseIndexedRow(entity, state, fromStorage, sender, ref result);
            }
            else {
                ReleaseRow(entity, state, fromStorage, sender, ref result);
            }
            if (!entity.IsValid) sender.Detach();
            result.ThrowIfFailed();
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            if (entity.References(state)) state.Release = EntityState.ReleaseStatus.None;
            if (_pendingReleases != null && _pendingReleases.Complete(entity) is { IsSuccess: false } completion) {
                if (failure != null) completion = Outcome<Exception>.Failure(failure).Combine(completion);
                completion.Attempt(World, static (in world) => world.EndHostCallback(null)).ThrowFailure();
            }
            else {
                World.EndHostCallback(failure);
            }
        }
    }

    private void ReleaseIndexedRow(Entity entity, EntityState state, bool fromStorage,
        in ReleaseEventSender sender, ref Outcome<Exception> result)
    {
        IndexChanges changes = default;
        try {
            changes.Prepare(entity, null, Owner.Indexes);
            ReleaseRow(entity, state, fromStorage, sender, ref result);
            if (!entity.IsValid && !changes.IsEmpty) {
                try {
                    changes.PublishMove(entity, [], this);
                }
                catch (Exception error) {
                    sender.Record(error);
                }
            }
        }
        finally {
            changes.Dispose();
        }
    }

    private void ReleaseRow(Entity entity, EntityState state, bool fromStorage,
        in ReleaseEventSender sender, ref Outcome<Exception> result)
    {
        World.Count--;
        if (entity.References(state)) state.Release = EntityState.ReleaseStatus.Notifying;
        if (OnEntityReleased is { } observers) NotifyReleased(entity, observers, sender);

        try {
            if (entity.Host != this) EntityState.ThrowMigrationChanged();
            state.Release = EntityState.ReleaseStatus.Removing;
            if (ManagedHost is { } managed) managed.ReleaseRow(state);
            else if (NativeHost is { } native) native.ReleaseRow(state);
            else if (fromStorage) ((IEntityRows<TEntity>)InnerHost).ReleaseRow(entity);
            else InnerHost.Release(entity);
        }
        catch (Exception error) {
            sender.Record(error);
            if (entity.References(state) && state.Slot >= 0) {
                World.Count++;
                try {
                    IndexChanges.Publish<IndexChanges.Add>(entity, Owner.Indexes);
                }
                catch (Exception restoreError) {
                    sender.Record(restoreError);
                }
                result = WorldEntityOwner.RestoreMembership(OnEntityReleased, entity, null, result);
            }
        }
    }

    private static void NotifyReleased(Entity entity, EntityHandler observers, in ReleaseEventSender sender)
    {
        if (observers.HasSingleTarget) {
            try {
                observers(entity);
            }
            catch (Exception error) {
                sender.Record(error);
            }
            return;
        }
        foreach (var observer in Delegate.EnumerateInvocationList(observers)) {
            try {
                observer(entity);
            }
            catch (Exception error) {
                sender.Record(error);
            }
        }
    }

    void IWorldEntityHost.AfterRelease(Entity entity, Action callback)
        => (_pendingReleases ??= new(ReleasePending)).AfterRelease(entity, callback);

    private sealed class PendingReleases(Action release) : Queue<(Entity Entity, bool FromStorage)>
    {
        public readonly Action Release = release;
        private Dictionary<Entity, Action>? _completions;

        public void AfterRelease(Entity entity, Action callback)
        {
            _completions ??= [];
            _completions[entity] = _completions.GetValueOrDefault(entity) + callback;
        }

        public Outcome<Exception> Complete(Entity entity)
        {
            var result = Outcome<Exception>.Success;
            if (_completions == null || !_completions.Remove(entity, out var callbacks)) return result;
            foreach (var callback in Delegate.EnumerateInvocationList(callbacks)) result = result.Attempt(callback);
            return result;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DeferRelease(Entity entity, bool fromStorage)
    {
        var pending = _pendingReleases ??= new(ReleasePending);
        pending.EnsureCapacity(pending.Count + 1);
        World.Dispatcher.RunAfterSend(pending.Release);
        pending.Enqueue((entity, fromStorage));
    }

    private void ReleasePending()
    {
        var (entity, fromStorage) = _pendingReleases!.Dequeue();
        if (!entity.IsValid) return;
        var state = entity.GetStateUnchecked();
        if (!ReferenceEquals(state.Host, this)) {
            state.Release = EntityState.ReleaseStatus.None;
            throw new InvalidOperationException("Entity changed its host while release was pending.");
        }
        Release(entity, state, fromStorage);
    }

    public void MoveOut(Entity entity, IEntityHost destination)
        => MoveOut(entity, destination, fromStorage: false);

    void IWorldEntityHost<TEntity>.MoveOutFromStorage(Entity entity, IEntityHost destination)
        => MoveOut(entity, destination, fromStorage: true);

    private void MoveOut(Entity entity, IEntityHost destination, bool fromStorage)
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        var state = GetEntityState(entity);
        if (state.IsTransitioning) EntityState.ThrowCannotMigrate();
        destination = ResolveOwner(destination);
        state.ValidateDestination(entity, destination, World);
        IndexChanges changes = default;
        try {
            if (destination is IReactiveEntityHost reactive && Owner.HasMoveOutObservers) {
                state.NotifyingMigration = true;
                World.BeginHostCallback();
                Exception? failure = null;
                try {
                    Owner.PrepareMove(entity, state, reactive, ref changes);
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
            using var move = state.BeginMove(entity);
            if (fromStorage) ((IEntityRows<TEntity>)InnerHost).WithdrawRow(entity, destination);
            else InnerHost.MoveOut(entity, destination);
            if (!changes.IsEmpty) World.StageIndexes(entity, changes);
        }
        catch (Exception error) {
            try {
                if (entity.Owner == Owner && state.Slot >= 0) changes.RestoreMove(entity, destination, error);
            }
            finally {
                changes.Dispose();
            }
            throw;
        }
    }

    public void MoveIn(Entity entity, in TEntity data, IEntityHost source)
        => MoveIn(entity, data, source, fromStorage: false);

    void IWorldEntityHost<TEntity>.MoveInFromStorage(Entity entity, in TEntity data, IEntityHost source)
        => MoveIn(entity, data, source, fromStorage: true);

    private void MoveIn(Entity entity, in TEntity data, IEntityHost source, bool fromStorage)
    {
        var value = data;
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        var state = entity.GetCurrentState();
        if (state.IsTransitioning) EntityState.ThrowCannotMigrate();
        World.BeginHostOperation();
        Exception? operationFailure = null;
        try {
            using var move = state.BeginMove(entity);
            ObjectDisposedException.ThrowIf(IsClosed, this);
            if (HasForeignStorage) ThrowForeignStorage();
            source = ResolveOwner(source);
            if (!ReferenceEquals(state.Host, source) || !ReferenceEquals(source.World, World)) {
                throw new InvalidOperationException("Migration source does not own the entity or belongs to another world.");
            }
            if (!move.IsPending) EntityState.ThrowMigrationChanged();
            Exception? admissionFailure = null;
            try {
                if (fromStorage) ((IEntityRows<TEntity>)InnerHost).AdoptRow(entity, value, source);
                else InnerHost.MoveIn(entity, value, source);
            }
            catch (Exception error) when (state.Slot >= 0 && ReferenceEquals(entity.Host, InnerHost)) {
                admissionFailure = error;
            }
            move.EnsureAdopted(source, this);
            ObjectDisposedException.ThrowIf(IsDisposed || World.IsClosingHost(this), this);
            state.Publish(Owner, state.Slot);
            if (source is IReactiveEntityHost reactive) {
                using var changes = World.TakeIndexes(entity);
                if (!changes.IsEmpty || Owner.HasMoveInObservers) {
                    state.NotifyingMigration = true;
                    World.BeginHostCallback();
                    try {
                        Owner.PublishMove(entity, reactive, changes);
                    }
                    catch (Exception error) when (admissionFailure is not null) {
                        throw new AggregateException(admissionFailure, error);
                    }
                    finally {
                        if (entity.References(state)) state.NotifyingMigration = false;
                        World.EndHostCallback(null);
                    }
                }
            }
            if (admissionFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(admissionFailure);
        }
        catch (Exception error) {
            operationFailure = error;
            throw;
        }
        finally {
            World.EndHostOperation(operationFailure);
        }
    }

    void IIndexedEntityHost.AttachIndex(IEntityIndex index)
        => Owner.AttachIndex(World, index, ref OnEntityCreated, ref OnEntityReleased);

    void IIndexedEntityHost.DetachIndex(IEntityIndex index)
        => Owner.DetachIndex(World, index, ref OnEntityCreated, ref OnEntityReleased);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanBatch(ReadOnlySpan<Entity> entities)
    {
        if (entities.IsEmpty) return false;
        if (!World.IsOwnerThread) World.ThrowNotOwner();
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
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        var state = GetEntityState(entity);
        if (state.IsTransitioning) EntityState.ThrowCannotMigrate();
        if (ManagedHost is { } managed) {
            managed.AddDefault(entity, state, initial);
        }
        else if (NativeHost is { } unmanaged) {
            unmanaged.AddDefault(entity, state, initial);
        }
        else {
            InnerHost.Add(entity, initial);
        }
        if (HasEntityEvents(state)) World.Dispatcher.SendAddAndSet<TComponent>(entity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddMany<TList>(Entity entity, in TList list) where TList : struct, IHList
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        var state = GetEntityState(entity);
        if (state.IsTransitioning) EntityState.ThrowCannotMigrate();
        if (!TList.IsStandard || (ManagedHost is null && NativeHost is null)) {
            InnerHost.AddMany(entity, list);
        }
        else {
            TList.HandleTypes(new BufferEntityHost<TEntity>.ComponentChecker());
            if (ManagedHost is { } managed) managed.AddManyAt(entity, state.Slot, list);
            else NativeHost!.AddManyAt(entity, state.Slot, list);
        }
        if (!TList.IsStandard || HasEntityEvents(state)) {
            TList.HandleTypes(new AddEventSender(entity, World.Dispatcher));
        }
    }

    public bool TryAddAll<TComponent>(ReadOnlySpan<Entity> entities, in TComponent initial)
    {
        if (ManagedHost is not null) return new EntityBatch(this, entities).TryAdd<TEntity, TComponent>(initial);
        if (entities.Length == 1 && InnerHost is BufferEntityHost<TEntity, ArrayBuffer<TEntity>>
            && InnerHost.GetType() == typeof(TInnerHost) && UsesDefaultBatchAdd) return false;
        if (!World.Dispatcher.HasNoTypedListeners<WorldEvents.Add<TComponent>>()
            || !World.Dispatcher.HasNoTypedListeners<WorldEvents.Set<TComponent>>()
            || !CanBatch(entities)) return false;
        if (InnerHost is BufferEntityHost<TEntity, ArrayBuffer<TEntity>> buffer
            && UsesDefaultBatchAdd && TryBatchAdd(buffer, entities, initial)) return true;
        return InnerHost.TryAddAll(entities, initial);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set<TComponent>(Entity entity, in TComponent value)
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        var state = GetEntityState(entity);
        if (state.Publication == EntityState.PublicationStatus.Staged) EntityState.ThrowUnpublished();
        ComponentOffset<TComponent> offset = EntityIndexer<TEntity, TComponent>.Offset;
        if (offset.Value != -1 && ManagedHost is { } managed) {
            ref var row = ref managed.Storage.GetOwnedRef(state.Slot);
            if (!World.TrySet(entity, ref offset.Get(ref row), value)) return;
        }
        else if (offset.Value != -1 && NativeHost is { } native) {
            ref var row = ref native.Storage.GetRef(state.Slot);
            if (!World.TrySet(entity, ref offset.Get(ref row), value)) return;
        }
        else {
            if (state.IsTransitioning && !Descriptor.Contains<TComponent>()) EntityState.ThrowCannotMigrate();
            if (state.IsLeaving) return;
            if (World.FindComponentIndex<TComponent>() is { } update && Descriptor.Contains<TComponent>()) {
                var previous = entity.Get<TComponent>();
                InnerHost.Set(entity, value);
                update(entity, previous, value);
            }
            else {
                InnerHost.Set(entity, value);
            }
        }

        if (HasEntityEvents(state) && entity.IsValid) World.Dispatcher.Send<WorldEvents.Set<TComponent>>(entity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Remove<TComponent>(Entity entity, out bool success)
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        var state = GetEntityState(entity);
        if (state.IsTransitioning && Descriptor.Contains<TComponent>()) EntityState.ThrowCannotMigrate();
        if (ManagedHost is null && NativeHost is null) {
            InnerHost.Remove<TComponent>(entity, out success);
        }
        else {
            success = EntityIndexer<TEntity, TComponent>.Offset != -1;
            if (!success) return;
            if (ManagedHost is { } managed) managed.RemoveAt<TComponent>(entity, state.Slot);
            else NativeHost!.RemoveAt<TComponent>(entity, state.Slot);
        }
        if (success && HasEntityEvents(state)) {
            World.Dispatcher.Send<WorldEvents.Remove<TComponent>>(entity);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RemoveMany<TList>(Entity entity) where TList : struct, IHList
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        var state = GetEntityState(entity);
        if (state.IsTransitioning) {
            foreach (var component in EntityDescriptor<TList>.Components) {
                if (Descriptor.Offsets.ContainsKey(component.Type)) EntityState.ThrowCannotMigrate();
            }
            return;
        }
        if (ManagedHost is { } managed) managed.RemoveManyAt<TList>(entity, state.Slot);
        else if (NativeHost is { } native) native.RemoveManyAt<TList>(entity, state.Slot);
        else InnerHost.RemoveMany<TList>(entity);
        if (!TList.IsStandard || HasEntityEvents(state)) {
            TList.HandleTypes(new RemoveEventSender(entity, World.Dispatcher, Descriptor));
        }
    }

    public bool TryRemoveAll<TComponent>(ReadOnlySpan<Entity> entities)
    {
        if (ManagedHost is not null) return new EntityBatch(this, entities).TryRemove<TEntity, TComponent>();
        if (entities.Length == 1 && InnerHost is BufferEntityHost<TEntity, ArrayBuffer<TEntity>>
            && InnerHost.GetType() == typeof(TInnerHost) && UsesDefaultBatchRemove) return false;
        if (!World.Dispatcher.HasNoTypedListeners<WorldEvents.Remove<TComponent>>() || !CanBatch(entities)) return false;
        if (InnerHost is BufferEntityHost<TEntity, ArrayBuffer<TEntity>> buffer
            && UsesDefaultBatchRemove && TryBatchRemove(buffer, entities, TypeProxy<TComponent>._)) return true;
        return InnerHost.TryRemoveAll<TComponent>(entities);
    }

    public bool Contains(Entity entity) => InnerHost.Contains(entity);
    public Entity GetEntity(int slot) => InnerHost.GetEntity(slot);
    public ref TEntity GetRef(int slot) => ref InnerHost.GetRef(slot);

    public ref byte GetByteRef(int slot)
        => ref ManagedHost is { } managed
            ? ref Unsafe.As<TEntity, byte>(ref managed.Storage.GetRef(slot))
            : ref InnerHost.GetByteRef(slot);

    public void GetHList<THandler>(int slot, in THandler handler)
        where THandler : IRefGenericHandler<IHList>
        => InnerHost.GetHList(slot, handler);

    public object Box(int slot) => InnerHost.Box(slot);

    public Span<Entity> UnsafeGetEntitySpan() => InnerHost.UnsafeGetEntitySpan();
    public bool TryGetSequentialBytes(out Span<byte> bytes)
        => ManagedHost is { } managed
            ? managed.TryGetSequentialBytes(out bytes)
            : InnerHost.TryGetSequentialBytes(out bytes);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TEntity GetOwnedRef(Entity entity)
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        var state = entity.GetState();
        if (!ReferenceEquals(state.Host, this)) ThrowOwnedHostChanged();
        return ref InnerHost.GetRef(state.Slot);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void NotifyOwnedSet<T>(Entity entity)
    {
        if (!World.IsOwnerThread) World.ThrowNotOwner();
        if (!ReferenceEquals(entity.Host, this)) ThrowOwnedHostChanged();
        World.Dispatcher.Send<WorldEvents.Set<T>>(entity);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowOwnedHostChanged()
        => throw new InvalidOperationException("Owned output changed its host.");

    public IEntityHost<UEntity> GetSiblingHost<UEntity>()
        where UEntity : struct, IHList
    {
        if (ManagedHost is not null) return World.GetArrayHost<UEntity>();
        if (NativeHost is not null) return World.GetUnmanagedArrayHost<UEntity>();
        return InnerHost.GetSiblingHost<UEntity>();
    }

    public IEnumerator<Entity> GetEnumerator() => InnerHost.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        if (IsDisposed) return;
        if (World.Actor?.TryRunCleanup(this, static (in item) => item.Dispose()) == true) return;
        if (World.HostCallbackDepth != 0 || World.Dispatcher.IsSending) {
            throw new InvalidOperationException("Cannot remove a host during entity callbacks or event dispatch.");
        }
        if (World.TryDisposeHost(this)) return;
        IsDisposed = true;
        try {
            WorldHostUtils.Dispose(this, InnerHost, in OnDisposed);
        }
        finally {
            OnEntityCreated = null;
            OnEntityReleased = null;
            Owner.MovedOut = null;
            Owner.MovedIn = null;
            OnDisposed = null;
            Relinquish(InnerHost);
        }
    }
}
