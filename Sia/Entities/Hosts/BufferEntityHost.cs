using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

public static class BufferEntityHost<TEntity>
    where TEntity : struct, IHList
{
    public static BufferEntityHost<TEntity, TBuffer> Create<TBuffer>(TBuffer buffer)
        where TBuffer : IBuffer<TEntity>
        => new(buffer);
}

public partial class BufferEntityHost<TEntity, TBuffer>(TBuffer buffer)
    : IEntityHost<TEntity>, IEntityHost.IMembership
    where TEntity : struct, IHList
    where TBuffer : IBuffer<TEntity>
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

    private TBuffer Storage { get; } = buffer;

    /// <summary>Exposes the buffer. A managed pooled buffer retains its backing when the host clears its rows.</summary>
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
        if (host is WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> world
            && world.InnerHost.GetType() == typeof(ArrayEntityHost<TEntity>)) return world.InnerHost.Storage;
        if (host.GetType() == typeof(ArrayEntityHost<TEntity>) && host is ArrayEntityHost<TEntity> array) return array.Storage;
        if (host.GetType() == typeof(BufferEntityHost<TEntity, ArrayBuffer<TEntity>>)
            && host is BufferEntityHost<TEntity, ArrayBuffer<TEntity>> direct) return direct.Storage;
        if (host.GetType() == typeof(BufferEntityHost<TEntity, IBuffer<TEntity>>)
            && host is BufferEntityHost<TEntity, IBuffer<TEntity>> wrapped) return wrapped.Storage as ArrayBuffer<TEntity>;
        return null;
    }

    private readonly EntityHandleList _entities = new();
    private EntityStatePool? _entityStates;
    private bool _ownsEntityStates = true;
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
        if (GetType() == typeof(ArrayEntityHost<TEntity>) && HListShape<TEntity>.IsStandard
            && Storage is ArrayBuffer<TEntity> arrayBuffer) {
            arrayBuffer.EnablePooling(world.HostState);
        }
    }

    public virtual Entity Create() => Create(default!);
    public virtual Entity Create(in TEntity initial)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (World is not null && (GetType() == typeof(ArrayEntityHost<TEntity>) || GetType() == typeof(UnmanagedArrayEntityHost<TEntity>))
            && HasRowCapacity(checked(Storage.Count + 1))) {
            ThrowIfGrowingRows();
            return AddRowWithinCapacity(EntityStates.Rent(), initial);
        }
        return AddRow(default, initial);
    }

    internal void CreateReserved(Entity entity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AddRow(entity, default);
    }

    public virtual void Release(Entity entity)
    {
        var state = GetEntityState(entity, out _);
        if (state.NotifyingMigration) {
            throw new InvalidOperationException("Cannot release an entity during a migration callback.");
        }
        MoveOut(state);
        EntityStates.Return(state);
    }

    public Entity GetEntity(int slot)
        => _entities[slot];

    bool IEntityHost.IMembership.Contains(Entity entity)
    {
        if (!(_useSlotLookup ??= CanUseSlotLookup())) return Enumerable.Contains(this, entity);
        var slot = entity.Slot;
        return (uint)slot < (uint)_entities.Count && _entities[slot] == entity;
    }

    private bool CanUseSlotLookup()
    {
        if (Storage is not (ArrayBuffer<TEntity> or UnmanagedArrayBuffer<TEntity>) || this is ICollection<Entity>) return false;
        var type = GetType();
        if (type == typeof(ArrayEntityHost<TEntity>) || type == typeof(UnmanagedArrayEntityHost<TEntity>)
            || type == typeof(BufferEntityHost<TEntity, TBuffer>)) return true;
        Func<int, Entity> getEntity = GetEntity;
        Func<IEnumerator<Entity>> getEnumerator = GetEnumerator;
        return getEntity == ((IEntityHost)this).GetEntity && getEnumerator == ((IEnumerable<Entity>)this).GetEnumerator;
    }

    public void MoveOut(Entity entity, IEntityHost destination)
    {
        var state = GetEntityState(entity, out _);
        if (state.IsTransitioning) {
            throw new InvalidOperationException("Cannot migrate an entity during release or a migration callback.");
        }
        if (!ReferenceEquals(destination.World, World)) {
            throw new InvalidOperationException("Migration destination belongs to another world.");
        }
        ObjectDisposedException.ThrowIf(destination.IsClosed, destination);
        MoveOut(state);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EntityState GetEntityState(in Entity entity, out int slot)
    {
        ThrowIfGrowingRows();
        var state = entity.GetStateUnchecked();
        slot = state?.Slot ?? -1;
        if ((uint)slot >= (uint)_entities.Count || _entities[slot] != entity) {
            entity.GetState();
            throw new InvalidOperationException("Entity belongs to another host.");
        }
        return state!;
    }

    private void MoveOut(EntityState state)
    {
        Version++;

        var slot = state.Slot;
        var lastSlot = Storage.Count - 1;

        if (slot != lastSlot) {
            GetOwnedRef(slot) = GetOwnedRef(lastSlot);
            var lastEntity = _entities[lastSlot];
            lastEntity.GetStateUnchecked().Slot = slot;
            _entities[slot] = lastEntity;
        }
        GetOwnedRef(lastSlot) = default!;
        _entities.RemoveAt(lastSlot);
        state.Move = EntityState.MoveStatus.MovedOut;
        Storage.Count--;
    }

    public void MoveIn(Entity entity, in TEntity data, IEntityHost source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var state = entity.GetCurrentState();
        if (state.IsTransitioning) {
            throw new InvalidOperationException("Cannot migrate an entity during release or a migration callback.");
        }
        var world = World;
        var previous = state.BeginMoveIn();
        world?.BeginHostOperation();
        Exception? failure = null;
        try {
            if (!ReferenceEquals(state.Host, source) || !ReferenceEquals(source.World, world) || source.ContainsEntity(entity)) {
                throw new InvalidOperationException("Entity has not moved out of a source host in this world.");
            }
            var version = Version;
            var slot = Storage.Count;
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (version != Version) throw new InvalidOperationException("The destination changed during migration.");
            EnsureRowCapacity(checked(slot + 1));
            ValidateMoveIn(entity);
            if (Storage is ArrayBuffer<TEntity> or UnmanagedArrayBuffer<TEntity>) AddRowWithinCapacity(entity, data);
            else AddMigrationRow(entity, data, slot);
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            state.EndMoveIn(previous);
            world?.EndHostOperation(failure);
        }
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

    private void EnsureRowCapacity(int count)
    {
        ThrowIfGrowingRows();
        if (HasRowCapacity(count)) return;
        var activity = World?.HostState;
        SetReservingRows(true);
        activity?.BeginStorageGrowth();
        try {
            _entities.EnsureCapacity(count);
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
    private Entity AddRow(Entity entity, in TEntity data)
    {
        var world = World;
        world?.BeginHostOperation();
        Exception? operationFailure = null;
        try {
            EnsureRowCapacity(checked(Storage.Count + 1));
            return AddRowWithinCapacity(entity == default ? EntityStates.Rent() : entity, data);
        }
        catch (Exception error) {
            operationFailure = error;
            throw;
        }
        finally {
            world?.EndHostOperation(operationFailure);
        }
    }

    private void ValidateMoveIn(Entity entity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var state = entity.GetCurrentState();
        if (state.Move != EntityState.MoveStatus.Pending || state.IsTransitioning) {
            throw new InvalidOperationException("The entity changed during migration.");
        }
    }

    private void AddMigrationRow(Entity entity, in TEntity data, int slot)
    {
        var world = World;
        var value = data;
        _growingRows = true;
        world?.BeginHostCallback();
        try {
            Storage.Count = checked(slot + 1);
            ref var row = ref Storage.GetRef(slot);
            ValidateMoveIn(entity);
            row = value;
            PublishRow(entity, slot);
            Version++;
        }
        catch (Exception error) {
            Outcome<Exception>.Failure(error)
                .Attempt((host: this, slot), static (in item) => item.host.Storage.Count = item.slot)
                .ThrowFailure();
        }
        finally {
            _growingRows = false;
            world?.EndHostCallback(null);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity AddRowWithinCapacity(Entity entity, in TEntity data)
    {
        Version++;
        var value = data;
        var slot = Storage.Count++;
        GetOwnedRef(slot) = value;
        return PublishRow(entity, slot);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity PublishRow(Entity entity, int slot)
    {
        var state = entity.GetStateUnchecked();
        state.Host = this;
        state.Slot = slot;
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
        return ref (storage is ArrayBuffer<TEntity> array
            ? ref array.GetOwnedRef(slot) : ref storage.GetRef(slot));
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
        if (state.IsTransitioning) {
            throw new InvalidOperationException("Cannot migrate an entity during release or a migration callback.");
        }
        Move(entity, state, this, HList.Cons(initial, GetOwnedRef(slot)), useBuiltIn: true);
    }

    internal void AddDefault<TComponent>(Entity entity, EntityState state, in TComponent initial)
    {
        if (EntityIndexer<TEntity, TComponent>.Offset != -1) {
            EntityExceptionHelper.ThrowComponentExisted<TComponent>();
        }
        Move(entity, state, this, HList.Cons(initial, GetOwnedRef(state.Slot)), useBuiltIn: true);
    }

    public virtual bool TryAddAll<TComponent>(ReadOnlySpan<Entity> entities, in TComponent initial) => false;

    public virtual bool TryRemoveAll<TComponent>(ReadOnlySpan<Entity> entities) => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Move<TDestination, TStorage, TSourceHost, TTargetHost>(
        WorldEntityHost<TEntity, TSourceHost> source, WorldEntityHost<TDestination, TTargetHost> target,
        BufferEntityHost<TDestination, TStorage> destination, Entity entity, in TDestination data)
        where TDestination : struct, IHList
        where TStorage : IBuffer<TDestination>
        where TSourceHost : IEntityHost<TEntity>, new()
        where TTargetHost : IEntityHost<TDestination>, new()
    {
        var state = GetEntityState(in entity, out _);
        if (!ReferenceEquals(source.World, target.World)) {
            throw new InvalidOperationException("Migration destination belongs to another world.");
        }
        ObjectDisposedException.ThrowIf(target.IsDisposed || destination._disposed || source.World.IsClosingHost(target), target);
        if (source.HasMigrationObservers || !destination.HasRowCapacity(checked(destination.Storage.Count + 1))) {
            MoveWithCallbacks(source, target, destination, entity, state, data);
            return;
        }
        destination.ThrowIfGrowingRows();
        MoveRow(source, target, destination, entity, state, data);
    }

    private void MoveWithCallbacks<TDestination, TStorage, TSourceHost, TTargetHost>(
        WorldEntityHost<TEntity, TSourceHost> source, WorldEntityHost<TDestination, TTargetHost> target,
        BufferEntityHost<TDestination, TStorage> destination, Entity entity, EntityState state, in TDestination data)
        where TDestination : struct, IHList
        where TStorage : IBuffer<TDestination>
        where TSourceHost : IEntityHost<TEntity>, new()
        where TTargetHost : IEntityHost<TDestination>, new()
    {
        source.World.BeginHostOperation();
        Exception? failure = null;
        try {
            if (source.NotifyMigration(entity, state, target, incoming: false)) {
                ObjectDisposedException.ThrowIf(target.IsDisposed || destination._disposed || source.World.IsClosingHost(target), target);
                GetEntityState(in entity, out _);
            }
            destination.EnsureRowCapacity(checked(destination.Storage.Count + 1));
            MoveRow(source, target, destination, entity, state, data);
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            source.World.EndHostOperation(failure);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MoveRow<TDestination, TStorage, TSourceHost, TTargetHost>(
        WorldEntityHost<TEntity, TSourceHost> source, WorldEntityHost<TDestination, TTargetHost> target,
        BufferEntityHost<TDestination, TStorage> destination, Entity entity, EntityState state, in TDestination data)
        where TDestination : struct, IHList
        where TStorage : IBuffer<TDestination>
        where TSourceHost : IEntityHost<TEntity>, new()
        where TTargetHost : IEntityHost<TDestination>, new()
    {
        var slot = destination.Storage.Count++;
        destination.GetOwnedRef(slot) = data;
        MoveOut(state);
        destination._entities.AddWithinCapacity(entity);
        state.Host = target;
        state.Slot = slot;
        destination.Version++;
        target.NotifyMigration(entity, state, source, incoming: true);
    }

    private static void Move<T>(Entity entity, T data, BufferEntityHost<TEntity, TBuffer> source)
        where T : struct, IHList
    {
        var state = source.GetEntityState(entity, out _);
        if (state.IsTransitioning) {
            throw new InvalidOperationException("Cannot migrate an entity during release or a migration callback.");
        }
        var host = state.Host!;
        var world = host.World;
        world?.BeginHostOperation();
        Exception? operationFailure = null;
        try {
            IEntityHost<T> sibling;
            state.NotifyingMigration = true;
            world?.BeginHostCallback();
            try {
                sibling = host.GetSiblingHost<T>();
            }
            finally {
                state.NotifyingMigration = false;
                world?.EndHostCallback(null);
            }
            host.MoveOut(entity, sibling);
            sibling.MoveIn(entity, data, host);
        }
        catch (Exception error) {
            operationFailure = error;
            throw;
        }
        finally {
            world?.EndHostOperation(operationFailure);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Move<T>(Entity entity, EntityState state, BufferEntityHost<TEntity, TBuffer> source,
        in T data, bool useBuiltIn)
        where T : struct, IHList
    {
        var host = state.Host!;
        var moved = data;
        if (useBuiltIn && typeof(T) != typeof(TEntity)
            && RuntimeFeature.IsDynamicCodeSupported && typeof(TBuffer) == typeof(ArrayBuffer<TEntity>)
            && host is WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> managed
            && managed.InnerHost.GetType() == typeof(ArrayEntityHost<TEntity>)
            && managed.World.TryGetHost<T, ArrayEntityHost<T>>(out var managedTarget)
            && managedTarget.InnerHost.GetType() == typeof(ArrayEntityHost<T>)) {
            source.Move(managed, managedTarget, managedTarget.InnerHost, entity, moved);
        }
        else if (useBuiltIn && typeof(T) != typeof(TEntity)
            && RuntimeFeature.IsDynamicCodeSupported && typeof(TBuffer) == typeof(UnmanagedArrayBuffer<TEntity>)
            && host is WorldEntityHost<TEntity, UnmanagedArrayEntityHost<TEntity>> unmanaged
            && unmanaged.InnerHost.GetType() == typeof(UnmanagedArrayEntityHost<TEntity>)
            && unmanaged.World.TryGetHost<T, UnmanagedArrayEntityHost<T>>(out var unmanagedTarget)
            && unmanagedTarget.InnerHost.GetType() == typeof(UnmanagedArrayEntityHost<T>)) {
            source.Move(unmanaged, unmanagedTarget, unmanagedTarget.InnerHost, entity, moved);
        }
        else Move(entity, moved, source);
    }

    private struct EntityMover(Entity e, BufferEntityHost<TEntity, TBuffer> source)
        : IGenericStructHandler<IHList>
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public readonly void Handle<T>(in T data)
            where T : struct, IHList
        {
            var state = e.GetStateUnchecked();
            if (state.IsTransitioning) {
                throw new InvalidOperationException("Cannot migrate an entity during release or a migration callback.");
            }
            Move(e, state, source, data, HListShape<TEntity>.IsStandard);
        }
    }

    private struct EntityComponentChecker : IGenericTypeHandler
    {
        public static EntityComponentChecker Instance = new();

        public readonly void Handle<T>()
        {
            if (EntityIndexer<TEntity, T>.Offset != -1) {
                EntityExceptionHelper.ThrowComponentExisted<T>();
            }
        }
    }

    public virtual void AddMany<TList>(Entity entity, in TList list)
        where TList : struct, IHList
    {
        TList.HandleTypes(EntityComponentChecker.Instance);

        GetEntityState(entity, out var slot);
        var mover = new EntityMover(entity, this);
        if (TryCopyRow(slot, out var row)) row.Concat(list, mover);
        else Storage.GetRef(slot).Concat(list, mover);
    }

    public virtual void Set<TComponent>(Entity entity, in TComponent value)
    {
        var offset = EntityIndexer<TEntity, TComponent>.Offset;
        if (offset == -1) {
            Add(entity, value);
            return;
        }
        GetEntityState(in entity, out var slot);
        var buffer = Storage;
        ref var data = ref (buffer is ArrayBuffer<TEntity> array
            ? ref array.GetOwnedRef(slot)
            : ref (buffer is UnmanagedArrayBuffer<TEntity> native
                ? ref native.GetRef(slot) : ref buffer.GetRef(slot)));
        Unsafe.As<TEntity, TComponent>(
            ref Unsafe.AddByteOffset(ref data, offset))
            = value;
    }

    public virtual void Remove<TComponent>(Entity entity, out bool success)
        => RemoveDefault<TComponent>(entity, null, out success);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RemoveDefault<TComponent>(Entity entity, EntityState? state, out bool success)
    {
        if (EntityIndexer<TEntity, TComponent>.Offset == -1) {
            success = false;
            return;
        }
        int slot;
        if (state is null) GetEntityState(entity, out slot);
        else slot = state.Slot;
        var mover = new EntityMover(entity, this);
        if (TryCopyRow(slot, out var row)) row.Remove(TypeProxy<TComponent>._, mover);
        else Storage.GetRef(slot).Remove(TypeProxy<TComponent>._, mover);
        success = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryCopyRow(int slot, out TEntity row)
    {
        if (HListShape<TEntity>.IsStandard && Storage is ArrayBuffer<TEntity> array) {
            // Migration can invoke callbacks after this copy.
            row = array.GetOwnedRef(slot);
            return true;
        }
        row = default;
        return false;
    }

    private readonly struct EntityComponentPredicate<TList> : IGenericPredicate
        where TList : struct, IHList
    {
        public static EntityComponentPredicate<TList> Instance = new();

        private struct TypeCollector(HashSet<Type> set) : IGenericTypeHandler
        {
            public readonly void Handle<T>()
                => set.Add(typeof(T));
        }

        private readonly HashSet<Type> _types = [];

        public EntityComponentPredicate()
            => TList.HandleTypes(new TypeCollector(_types));

        public readonly bool Predicate<T>(in T value)
            => !_types.Contains(typeof(T));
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
        var mover = new FilteredHListMover(entity, this);
        if (HListShape<TList>.IsStandard && TryCopyRow(slot, out var row)) {
            row.Filter(EntityComponentPredicate<TList>.Instance, mover);
        }
        else Storage.GetRef(slot).Filter(EntityComponentPredicate<TList>.Instance, mover);
    }

    public virtual IEntityHost<UEntity> GetSiblingHost<UEntity>()
        where UEntity : struct, IHList
        => throw new NotSupportedException("Sibling host not supported");

    public virtual void GetSiblingHostType<UEntity, THandler>(in THandler hostTypeHandler)
        where UEntity : struct, IHList
        where THandler : IGenericConcreteTypeHandler<IEntityHost<UEntity>>
        => throw new NotSupportedException("Sibling host not supported");

    public Span<Entity> UnsafeGetEntitySpan()
        => _entities.BorrowSpan();

    public object Box(int slot)
        => Storage is ArrayBuffer<TEntity> array ? array.ReadRow(slot) : Storage.GetRef(slot);

    public IEnumerator<Entity> GetEnumerator() => _entities.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        ThrowIfGrowingRows();
        if (Count != 0 && World is { } world && (world.HostCallbackDepth != 0 || world.Dispatcher.IsSending)) {
            throw new InvalidOperationException("Cannot remove a host during entity callbacks or event dispatch.");
        }
        if (_disposed) return;
        _disposed = true;
        foreach (var entity in _entities) {
            var state = entity.GetStateUnchecked();
            if (_ownsEntityStates) {
                state.Host = null;
                state.Slot = -1;
            }
            else {
                EntityStates.Return(state);
            }
        }
        _entities.Dispose();
        if (_ownsEntityStates) {
            _entityStates?.Retire();
        }
        if (Storage is ArrayBuffer<TEntity> array) {
            array.DetachHost();
            array.ClearRows();
        }
        else {
            Storage.AsSpan()[..Storage.Count].Clear();
            Storage.Count = 0;
        }
        Storage.Dispose();
        World = null;
        OnDisposed?.Invoke(this);
        GC.SuppressFinalize(this);
    }

}
