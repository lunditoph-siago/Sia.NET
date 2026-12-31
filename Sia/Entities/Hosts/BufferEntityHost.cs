using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

internal interface IEntityRows
{
    World? World { get; }
    ref object? Owner { get; }
    EntityDescriptor Descriptor { get; }
    ReadOnlySpan<Entity> Entities { get; }
}

internal interface IEntityRows<TEntity> : IEntityRows where TEntity : struct, IHList
{
    Entity CreateRow(in TEntity initial);
    void ReleaseRow(in Entity entity);
    void WithdrawRow(Entity entity, IEntityHost destination);
    void AdoptRow(Entity entity, in TEntity data, IEntityHost source);
}

public static class BufferEntityHost<TEntity>
    where TEntity : struct, IHList
{
    internal readonly struct ComponentChecker : IGenericTypeHandler
    {
        public readonly void Handle<T>()
        {
            if (EntityIndexer<TEntity, T>.Offset != -1) {
                EntityExceptionHelper.ThrowComponentExisted<T>();
            }
        }
    }

    public static BufferEntityHost<TEntity, TBuffer> Create<TBuffer>(TBuffer buffer)
        where TBuffer : notnull, IBuffer<TEntity>
        => new(buffer);
}

public partial class BufferEntityHost<TEntity, TBuffer>
    : IEntityHost<TEntity>, IEntityRows<TEntity>
    where TEntity : struct, IHList
    where TBuffer : notnull, IBuffer<TEntity>
{
    public event Action<IEntityHost>? OnDisposed;

    public Type EntityType => typeof(TEntity);
    public EntityDescriptor Descriptor { get; } = EntityDescriptor.Get<TEntity>();

    public World? World { get; private set; }

    public int Capacity => Storage.Capacity;
    public int Count => Storage.Count;
    public int Version { get; private set; }

    public bool TryGetSequentialBytes(out Span<byte> bytes)
    {
        if (Storage.Count == 0
            || RuntimeHelpers.IsReferenceOrContainsReferences<TEntity>()
            || (long)Storage.Count * Unsafe.SizeOf<TEntity>() > int.MaxValue) {
            bytes = default;
            return false;
        }
        bytes = MemoryMarshal.Cast<TEntity, byte>(Storage.AsSpan());
        return true;
    }

    internal TBuffer Storage { get; }
    private readonly EntityOwner _owner;

    public BufferEntityHost(TBuffer buffer)
    {
        Storage = buffer;
        _usesBuiltInStorage = buffer is ArrayBuffer<TEntity> or UnmanagedArrayBuffer<TEntity>;
        _owner = new(this);
    }

    public TBuffer Buffer {
        get {
            var storage = Storage;
            if (storage is ArrayBuffer<TEntity> array) array.MarkExposed();
            return storage;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ArrayBuffer<TEntity>? GetManagedSliceBuffer(IEntityHost host)
    {
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<TEntity>()) return null;
        if (host is IEntityRowSource { FixedRows: ArrayEntityHost<TEntity> managed }) return managed.Storage;
        if (host.GetType() == typeof(ArrayEntityHost<TEntity>) && host is ArrayEntityHost<TEntity> array) return array.Storage;
        if (host.GetType() == typeof(BufferEntityHost<TEntity, ArrayBuffer<TEntity>>)
            && host is BufferEntityHost<TEntity, ArrayBuffer<TEntity>> direct) return direct.Storage;
        if (host.GetType() == typeof(BufferEntityHost<TEntity, IBuffer<TEntity>>)
            && host is BufferEntityHost<TEntity, IBuffer<TEntity>> wrapped) return wrapped.Storage as ArrayBuffer<TEntity>;
        return null;
    }

    private readonly EntityHandleList _entities = new();
    private readonly bool _usesBuiltInStorage;
    private EntityStatePool? _entityStates;
    private bool _ownsEntityStates = true;
    private object? _hostOwner;
    ref object? IEntityRows.Owner => ref _hostOwner;
    private bool _disposed;
    private bool _growingRows;
    private bool? _useSlotLookup;

    public bool IsClosed => _disposed;

    private EntityStatePool EntityStates {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _entityStates ??= new();
    }

    void IEntityHost.OnInitialize(World world)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (World != world && World is { IsOwnerThread: false }) throw new InvalidOperationException(World.NotOwnerMessage);
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        ObjectDisposedException.ThrowIf(world.IsDisposed, world);
        ThrowIfGrowingRows();
        if (_hostOwner is World owner && !ReferenceEquals(world, owner)) {
            throw new InvalidOperationException("The host is registered in another world.");
        }
        if (_hostOwner is not (null or Sia.World or IWorldEntityHost)) {
            throw new InvalidOperationException("The host is reserved for standalone storage.");
        }
        if (Count != 0) {
            throw new InvalidOperationException(
                "Cannot initialize a non-empty host.");
        }
        if (_ownsEntityStates) {
            _entityStates?.Retire();
        }
        _entityStates = world.EntityStates;
        _ownsEntityStates = false;
        World = world;
        if (GetType() == typeof(ArrayEntityHost<TEntity>) && TEntity.IsStandard
            && Storage is ArrayBuffer<TEntity> arrayBuffer) {
            arrayBuffer.EnablePooling(world.StorageGrowth);
        }
    }

    public virtual Entity Create() => Create(default!);
    public virtual Entity Create(in TEntity initial)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var wrapper = _hostOwner as IWorldEntityHost<TEntity>;
        if (wrapper is { CreatingRow: false }) {
            return wrapper.CreateFromStorage(initial);
        }
        if (wrapper is not null && !ReferenceEquals(wrapper.World, World)) {
            throw new InvalidOperationException("The inner host belongs to another world.");
        }
        if (_hostOwner is World { IsOwnerThread: false }) throw new InvalidOperationException(World.NotOwnerMessage);
        var entity = CreateRow(initial);
        wrapper?.AcceptRow(entity);
        return entity;
    }

    Entity IEntityRows<TEntity>.CreateRow(in TEntity initial) => CreateRow(initial);

    private Entity CreateRow(in TEntity initial)
    {
        var value = initial;
        return _usesBuiltInStorage && TryReserveRowWithinCapacity(out var slot)
            ? AddRowWithinCapacity(EntityStates.Rent(), value, slot, _owner)
            : AddRow(value);
    }

    internal void CreateReserved(Entity entity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var slot = ReserveRow();
        AddRowWithinCapacity(entity, default, slot, _owner);
    }

    public virtual void Release(Entity entity)
    {
        var state = GetEntityState(entity, out _);
        if (state.Release != EntityState.ReleaseStatus.Removing) {
            if (_hostOwner is IWorldEntityHost<TEntity> owner) {
                owner.ReleaseFromStorage(entity);
                return;
            }
            if (_hostOwner is World { IsOwnerThread: false }) throw new InvalidOperationException(World.NotOwnerMessage);
        }
        if (state.NotifyingMigration) {
            throw new InvalidOperationException("Cannot release an entity during a migration callback.");
        }
        MoveOut(state, release: true);
    }

    private void DetachClosingTarget(EntityState state)
    {
        state.HasPendingListenerCleanup = false;
        ((state.Host as IWorldEntityHost)?.World ?? World)?.Dispatcher.DetachClosingTarget(state);
    }

    public Entity GetEntity(int slot)
        => _entities[slot];

    bool IEntityHost.Contains(Entity entity)
    {
        if (!(_useSlotLookup ??= CanUseSlotLookup())) return Enumerable.Contains(this, entity);
        return _entities.ContainsAt(entity.GetStateUnchecked()?.Slot ?? -1, in entity);
    }

    private bool CanUseSlotLookup()
    {
        if (!_usesBuiltInStorage || this is ICollection<Entity>) return false;
        var type = GetType();
        if (type == typeof(ArrayEntityHost<TEntity>) || type == typeof(UnmanagedArrayEntityHost<TEntity>)
            || type == typeof(BufferEntityHost<TEntity, TBuffer>)) return true;
        Func<int, Entity> getEntity = GetEntity;
        Func<IEnumerator<Entity>> getEnumerator = GetEnumerator;
        return getEntity == ((IEntityHost)this).GetEntity && getEnumerator == ((IEnumerable<Entity>)this).GetEnumerator;
    }

    public void MoveOut(Entity entity, IEntityHost destination)
    {
        if (_hostOwner is IWorldEntityHost<TEntity> owner && entity.GetCurrentState().Move != EntityState.MoveStatus.Pending) {
            owner.MoveOutFromStorage(entity, destination);
            return;
        }
        WithdrawRow(entity, destination);
    }

    void IEntityRows<TEntity>.WithdrawRow(Entity entity, IEntityHost destination) => WithdrawRow(entity, destination);

    private void WithdrawRow(Entity entity, IEntityHost destination)
    {
        if ((_hostOwner as World ?? World) is { IsOwnerThread: false }) throw new InvalidOperationException(World.NotOwnerMessage);
        var state = GetEntityState(entity, out _);
        if (state.IsTransitioning) throw new InvalidOperationException(EntityState.CannotMigrateMessage);
        destination = WorldHostUtils.ResolveOwner(destination);
        if (ReferenceEquals(state.Host, this) && destination is IWorldEntityHost) {
            throw new NotSupportedException("Cannot move a standalone entity into a world host.");
        }
        state.ValidateDestination(entity, destination, World);
        MoveOut(state);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EntityState GetEntityState(scoped in Entity entity, out int slot)
    {
        ThrowIfGrowingRows();
        var state = entity.GetStateUnchecked();
        slot = state?.Slot ?? -1;
        if (!_entities.ContainsAt(slot, in entity)) {
            entity.GetState();
            throw new InvalidOperationException("Entity belongs to another host.");
        }
        return state!;
    }

    private void MoveOut(EntityState state, bool release = false)
    {
        var slot = state.Slot;
        var lastSlot = _entities.Count - 1;
        if (Storage is ArrayBuffer<TEntity> array) {
            ref var last = ref array.GetOwnedRef(lastSlot);
            if (slot != lastSlot) array.GetOwnedRef(slot) = last;
            last = default!;
            array.Count = lastSlot;
        }
        else if (Storage is UnmanagedArrayBuffer<TEntity> native) {
            var rows = native.AsSpan();
            if (slot != lastSlot) rows[slot] = rows[lastSlot];
            rows[lastSlot] = default!;
            native.Count = lastSlot;
        }
        else {
            RemoveBufferRow(state, slot, lastSlot, release);
            return;
        }
        RemoveHandle(state, slot, release);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveHandle(EntityState state, int slot, bool release)
    {
        Version++;
        _entities.RemoveAt(slot);
        state.Withdraw();
        if (release) {
            if (state.HasPendingListenerCleanup) DetachClosingTarget(state);
            EntityStates.Return(state);
        }
    }

    private void RemoveBufferRow(EntityState state, int slot, int lastSlot, bool release)
    {
        var world = World;
        _growingRows = true;
        world?.BeginHostCallback();
        Exception? failure = null;
        try {
            if (Storage.Count != lastSlot + 1) {
                throw new InvalidOperationException("The buffer count does not match the published entities.");
            }
            ref var tail = ref Storage.GetRef(lastSlot);
            var last = tail;
            try {
                if (RuntimeHelpers.IsReferenceOrContainsReferences<TEntity>()) tail = default!;
                Storage.Count = lastSlot;
                if (slot != lastSlot) Storage.GetRef(slot) = last;
            }
            catch (Exception error) {
                Outcome<Exception>.Failure(error)
                    .Attempt((host: this, count: lastSlot + 1), static (in item) => item.host.Storage.Count = item.count)
                    .Attempt((host: this, slot: lastSlot, value: last), static (in item) => item.host.Storage.GetRef(item.slot) = item.value)
                    .ThrowIfFailed();
            }
            RemoveHandle(state, slot, release);
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            _growingRows = false;
            world?.EndHostCallback(failure);
        }
    }

    public void MoveIn(Entity entity, in TEntity data, IEntityHost source)
    {
        if (_hostOwner is IWorldEntityHost<TEntity> owner && entity.GetCurrentState().Move != EntityState.MoveStatus.Pending) {
            owner.MoveInFromStorage(entity, data, source);
            return;
        }
        AdoptRow(entity, data, source);
    }

    void IEntityRows<TEntity>.AdoptRow(Entity entity, in TEntity data, IEntityHost source)
        => AdoptRow(entity, data, source);

    private void AdoptRow(Entity entity, in TEntity data, IEntityHost source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((_hostOwner as World ?? World) is { IsOwnerThread: false }) throw new InvalidOperationException(World.NotOwnerMessage);
        var state = entity.GetCurrentState();
        if (state.IsTransitioning) throw new InvalidOperationException(EntityState.CannotMigrateMessage);
        var value = data;
        var world = World;
        world?.BeginHostOperation();
        Exception? failure = null;
        try {
            using var move = state.BeginMove(entity);
            if (!ReferenceEquals(state.Host, source) || !ReferenceEquals(source.World, world) || source.Contains(entity)) {
                throw new InvalidOperationException("Entity has not moved out of a source host in this world.");
            }
            var slot = ReserveRow();
            ValidateMoveIn(entity);
            if (_usesBuiltInStorage) AddRowWithinCapacity(entity, value, slot, _owner);
            else AddBufferRow(entity, value, slot);
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            world?.EndHostOperation(failure);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReserveRowWithinCapacity(out int slot)
    {
        slot = Storage.Count;
        if (!HasRowCapacity(checked(slot + 1))) return false;
        ThrowIfGrowingRows();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ReserveRow()
    {
        var slot = _usesBuiltInStorage ? Storage.Count : GetBufferAppendSlot();
        ReserveRowCapacity(checked(slot + 1));
        return slot;
    }

    private int GetBufferAppendSlot()
    {
        ThrowIfGrowingRows();
        var version = Version;
        var slot = Storage.Count;
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (version != Version) throw new InvalidOperationException("The destination changed while reading its row count.");
        return slot;
    }

    private void ValidateMoveIn(Entity entity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        entity.GetCurrentState().ValidateMoveIn();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfGrowingRows()
    {
        if (_growingRows || World is { IsGrowingEntityStorage: true } || Storage is ArrayBuffer<TEntity> { IsReservingRows: true }) {
            throw new InvalidOperationException("Cannot modify an entity host during storage growth.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasRowCapacity(int count)
        => count <= _entities.Capacity && (Storage is not ArrayBuffer<TEntity> array || count <= array.BackingLength);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ReserveRowCapacity(int count)
    {
        ThrowIfGrowingRows();
        if (!HasRowCapacity(count)) GrowRows(count);
    }

    private void GrowRows(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var activity = World?.HostState;
        SetReservingRows(true);
        activity?.BeginStorageGrowth();
        try {
            _entities.ReserveCapacity(count);
            if (Storage is ArrayBuffer<TEntity> array && count > array.BackingLength) array.Resize(count);
        }
        finally {
            activity?.EndStorageGrowth();
            SetReservingRows(false);
        }
    }

    private void SetReservingRows(bool reserving)
    {
        _growingRows = reserving;
        if (Storage is ArrayBuffer<TEntity> array) array.IsReservingRows = reserving;
        else if (Storage is UnmanagedArrayBuffer<TEntity> unmanaged) unmanaged.IsReservingRows = reserving;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity AddRow(in TEntity data)
    {
        var world = World;
        world?.BeginHostOperation();
        Exception? operationFailure = null;
        try {
            var slot = ReserveRow();
            return _usesBuiltInStorage
                ? AddRowWithinCapacity(EntityStates.Rent(), data, slot, _owner)
                : AddBufferRow(default, data, slot);
        }
        catch (Exception error) {
            operationFailure = error;
            throw;
        }
        finally {
            world?.EndHostOperation(operationFailure);
        }
    }

    private Entity AddBufferRow(Entity entity, in TEntity data, int slot)
    {
        var world = World;
        _growingRows = true;
        world?.BeginHostCallback();
        try {
            Storage.Count = checked(slot + 1);
            ref var row = ref Storage.GetRef(slot);
            if (entity == default) entity = EntityStates.Rent();
            else ValidateMoveIn(entity);
            row = data;
            Version++;
            return PublishRow(entity, slot, _owner);
        }
        catch (Exception error) {
            return Outcome<Exception>.Failure(error)
                .Attempt((host: this, slot), static (in item) => item.host.Storage.Count = item.slot)
                .ThrowFailure<Entity>();
        }
        finally {
            _growingRows = false;
            world?.EndHostCallback(null);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Entity AddRowWithinCapacity(Entity entity, in TEntity data, int slot, EntityOwner owner)
    {
        Version++;
        WriteNewRow(slot, data);
        return PublishRow(entity, slot, owner);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteNewRow(int slot, in TEntity data)
    {
        Storage.Count = slot + 1;
        GetOwnedRef(slot) = data;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity PublishRow(Entity entity, int slot, EntityOwner owner)
    {
        entity.GetStateUnchecked().Publish(owner, slot);
        _entities.AddWithinCapacity(entity);
        return entity;
    }

    public ref byte GetByteRef(int slot)
        => ref Unsafe.As<TEntity, byte>(ref GetRef(slot));

    public ref TEntity GetRef(int slot)
        => ref Storage.GetRef(slot);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref TEntity GetOwnedRef(int slot)
    {
        var storage = Storage;
        if (storage is ArrayBuffer<TEntity> array) return ref array.GetOwnedRef(slot);
        if (storage is UnmanagedArrayBuffer<TEntity> native) return ref native.GetRef(slot);
        return ref storage.GetRef(slot);
    }

    public void GetHList<THandler>(int slot, in THandler handler)
        where THandler : IRefGenericHandler<IHList>
        => handler.Handle(ref Storage.GetRef(slot));

    public virtual void Add<TComponent>(Entity entity, in TComponent initial)
    {
        if (EntityIndexer<TEntity, TComponent>.Offset != -1) {
            EntityExceptionHelper.ThrowComponentExisted<TComponent>();
        }
        var state = GetEntityState(entity, out var slot);
        if (state.IsTransitioning) throw new InvalidOperationException(EntityState.CannotMigrateMessage);
        Move(entity, state, HList.Cons(initial, GetOwnedRef(slot)));
    }

    internal void AddDefault<TComponent>(Entity entity, EntityState state, in TComponent initial)
    {
        if (EntityIndexer<TEntity, TComponent>.Offset != -1) {
            EntityExceptionHelper.ThrowComponentExisted<TComponent>();
        }
        Move(entity, state, HList.Cons(initial, GetOwnedRef(state.Slot)));
    }

    public virtual bool TryAddAll<TComponent>(ReadOnlySpan<Entity> entities, in TComponent initial) => false;

    public virtual bool TryRemoveAll<TComponent>(ReadOnlySpan<Entity> entities) => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MoveRow<TDestination, TStorage>(
        BufferEntityHost<TDestination, TStorage> destination, EntityOwner owner, int slot,
        Entity entity, EntityState state, in TDestination data)
        where TDestination : struct, IHList
        where TStorage : notnull, IBuffer<TDestination>
    {
        destination.WriteNewRow(slot, data);
        MoveOut(state);
        destination._entities.AddWithinCapacity(entity);
        state.Publish(owner, slot);
        destination.Version++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal EntityState ValidateRow(in Entity entity)
        => GetEntityState(in entity, out _);

    internal void ReleaseRow(in Entity entity)
        => MoveOut(ValidateRow(entity), release: true);

    void IEntityRows<TEntity>.ReleaseRow(in Entity entity) => ReleaseRow(entity);

    internal TEntity ReadRow(int slot) => GetOwnedRef(slot);

    internal void RestoreRow(Entity entity, EntityOwner owner, int slot, in TEntity data)
    {
        AdoptRow(entity, data, owner.Host);
        var state = entity.GetStateUnchecked();
        var end = state.Slot;
        state.Publish(owner, end);
        if (slot >= end || !_usesBuiltInStorage) return;
        GetOwnedRef(end) = GetOwnedRef(slot);
        GetOwnedRef(slot) = data;
        _entities.Swap(slot, end);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Move<T>(Entity entity, EntityState state, T data)
        where T : struct, IHList
        => WorldMigration<TEntity, TBuffer>.Move(this, entity, state, in data);

    private struct EntityMover(Entity e, BufferEntityHost<TEntity, TBuffer> source)
        : IGenericStructHandler<IHList>
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public readonly void Handle<T>(in T data)
            where T : struct, IHList
        {
            var state = source.GetEntityState(e, out _);
            if (state.IsTransitioning) throw new InvalidOperationException(EntityState.CannotMigrateMessage);
            if (TEntity.IsStandard) source.Move(e, state, data);
            else {
                var row = data;
                WorldMigration<TEntity, TBuffer>.MoveViaSibling(source, e, row);
            }
        }
    }

    public virtual void AddMany<TList>(Entity entity, in TList list)
        where TList : struct, IHList
    {
        TList.HandleTypes(new BufferEntityHost<TEntity>.ComponentChecker());
        GetEntityState(entity, out var slot);
        AddManyAt(entity, slot, list);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AddManyAt<TList>(Entity entity, int slot, in TList list)
        where TList : struct, IHList
    {
        var mover = new EntityMover(entity, this);
        if (TryCopyRow(slot, out var row)) row.Concat(list, mover);
        else Storage.GetRef(slot).Concat(list, mover);
    }

    public virtual void Set<TComponent>(Entity entity, in TComponent value)
    {
        ComponentOffset<TComponent> offset = EntityIndexer<TEntity, TComponent>.Offset;
        if (offset.Value == -1) {
            Add(entity, value);
            return;
        }
        GetEntityState(in entity, out var slot);
        offset.Get(ref GetOwnedRef(slot)) = value;
    }

    public virtual void Remove<TComponent>(Entity entity, out bool success)
    {
        if (EntityIndexer<TEntity, TComponent>.Offset == -1) {
            success = false;
            return;
        }
        GetEntityState(entity, out var slot);
        RemoveAt<TComponent>(entity, slot);
        success = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RemoveAt<TComponent>(Entity entity, int slot)
    {
        var mover = new EntityMover(entity, this);
        if (TryCopyRow(slot, out var row)) row.Remove(TypeProxy<TComponent>._, mover);
        else Storage.GetRef(slot).Remove(TypeProxy<TComponent>._, mover);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryCopyRow(int slot, out TEntity row)
    {
        if (TEntity.IsStandard && Storage is ArrayBuffer<TEntity> array) {
            row = array.GetOwnedRef(slot);
            return true;
        }
        row = default;
        return false;
    }

    private readonly struct EntityComponentPredicate<TList> : IGenericPredicate
        where TList : struct, IHList
    {
        public static readonly EntityComponentPredicate<TList> s_instance = new();

        private struct TypeCollector(HashSet<Type> set) : IGenericTypeHandler
        {
            public readonly void Handle<T>()
                => set.Add(typeof(T));
        }

        private readonly HashSet<Type> _types = [];

        public EntityComponentPredicate()
            => TList.HandleTypes(new TypeCollector(_types));

        private static class Component<T>
        {
            public static readonly bool Keep = !s_instance._types.Contains(typeof(T));
        }

        public readonly bool Predicate<T>(in T value) => Component<T>.Keep;
    }

    private struct FilteredHListMover(Entity e, BufferEntityHost<TEntity, TBuffer> source)
        : IGenericStructHandler<IHList>
    {
        public readonly void Handle<T>(in T value)
            where T : struct, IHList
        {
            if (typeof(T) == typeof(TEntity)) {
                return;
            }
            new EntityMover(e, source).Handle(value);
        }
    }

    public virtual void RemoveMany<TList>(Entity entity)
        where TList : struct, IHList
    {
        GetEntityState(entity, out var slot);
        RemoveManyAt<TList>(entity, slot);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RemoveManyAt<TList>(Entity entity, int slot)
        where TList : struct, IHList
    {
        var mover = new FilteredHListMover(entity, this);
        if (TList.IsStandard && TryCopyRow(slot, out var row)) {
            row.Filter(EntityComponentPredicate<TList>.s_instance, mover);
        }
        else Storage.GetRef(slot).Filter(EntityComponentPredicate<TList>.s_instance, mover);
    }

    public virtual IEntityHost<UEntity> GetSiblingHost<UEntity>()
        where UEntity : struct, IHList
        => throw new NotSupportedException("Sibling host not supported");

    public Span<Entity> UnsafeGetEntitySpan()
        => _entities.BorrowSpan();

    internal ReadOnlySpan<Entity> EntityHandles => _entities.AsSpan();
    ReadOnlySpan<Entity> IEntityRows.Entities => EntityHandles;

    public object Box(int slot)
        => Storage is ArrayBuffer<TEntity> array ? array.ReadRow(slot) : Storage.GetRef(slot);

    public IEnumerator<Entity> GetEnumerator() => _entities.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        if (_disposed) return;
        if (_hostOwner is IWorldEntityHost { IsDisposed: false } wrapper) {
            wrapper.Dispose();
            return;
        }
        if (_hostOwner is World registered && this is IReactiveEntityHost host) {
            if (registered.Actor?.TryRunCleanup(this, static (in item) => item.Dispose()) == true) return;
            if (registered.TryDisposeHost(host)) return;
        }
        ThrowIfGrowingRows();
        if (_entities.Count != 0 && World is { } world && (world.HostCallbackDepth != 0 || world.Dispatcher.IsSending)) {
            throw new InvalidOperationException("Cannot remove a host during entity callbacks or event dispatch.");
        }
        _disposed = true;
        foreach (var entity in _entities) {
            var state = entity.GetStateUnchecked();
            if (state.HasPendingListenerCleanup) DetachClosingTarget(state);
            if (_ownsEntityStates) {
                state.Publish(null, -1);
            }
            else {
                EntityStates.Return(state);
            }
        }
        _entities.Dispose();
        if (_ownsEntityStates) {
            _entityStates?.Retire();
        }
        var result = Outcome<Exception>.Success
            .Attempt(this, static (in owner) => {
                var storage = owner.Storage;
                if (storage is ArrayBuffer<TEntity> array) {
                    array.DetachHost();
                    array.ClearRows();
                }
                else {
                    storage.AsSpan()[..storage.Count].Clear();
                    storage.Count = 0;
                }
            })
            .Attempt(Storage, static (in storage) => storage.Dispose());
        World = null;
        foreach (var observer in Delegate.EnumerateInvocationList(OnDisposed)) {
            result = result.Attempt((observer, host: this), static (in item) => item.observer(item.host));
        }
        OnDisposed = null;
        GC.SuppressFinalize(this);
        result.ThrowIfFailed();
    }

}
