using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

using HostSlot = (IReactiveEntityHost? Host, int Position);

public partial class World
{
    internal sealed class ImportBatch(List<Entity> entities, ImportBatch? outer)
    {
        private HashSet<Entity>? _members;
        public readonly ImportBatch? Outer = outer;

        public bool Contains(Entity entity) => (_members ??= new(entities)).Contains(entity);
    }

    internal ImportBatch? Publishing;

    internal bool IsImportParentAllowed(Entity child, Entity parent, bool entering)
    {
        var publication = parent.GetStateUnchecked().Publication;
        if (publication is not (EntityState.PublicationStatus.Published or EntityState.PublicationStatus.Staged)) return false;
        for (var batch = Publishing; batch != null; batch = batch.Outer) {
            if (batch.Contains(parent)) return entering && batch.Contains(child);
        }
        return publication == EntityState.PublicationStatus.Published;
    }

    internal readonly record struct HostRegistration(int Index, IReactiveEntityHost Host);

    internal sealed class HostActivity : BufferGrowth
    {
        private WeakReference<World>? _world;
        public int CallbackDepth;

        public void AttachWorld(World world)
        {
            if (Volatile.Read(ref _world) is null) {
                Interlocked.CompareExchange(ref _world, new(world), null);
            }
        }

        public override Lease Enter()
        {
            var world = _world?.TryGetTarget(out var owner) == true ? owner
                : throw new InvalidOperationException("Cannot grow an entity buffer while its world is being finalized.");
            BeginStorageGrowth();
            return new(this, world);
        }

        protected override void Exit(object owner, Exception? failure)
        {
            EndStorageGrowth();
            GC.KeepAlive(owner);
            ((World)owner).FlushHostReleases(failure);
        }

        public void BeginStorageGrowth()
        {
            IsGrowingStorage = true;
            CallbackDepth++;
        }

        public void EndStorageGrowth()
        {
            CallbackDepth--;
            IsGrowingStorage = false;
        }
    }

    public event Action<IReactiveEntityHost>? OnEntityHostAdded;
    public event Action<IReactiveEntityHost>? OnEntityHostRemoved;
    internal event Action<World>? OnClearingHosts;

    public IReadOnlyList<IReactiveEntityHost> Hosts => _hosts;
    IReadOnlyList<IEntityHost> IEntityQuery.Hosts => _hosts;

    internal readonly HostActivity HostState = new();
    internal BufferGrowth StorageGrowth {
        get {
            HostState.AttachWorld(this);
            return HostState;
        }
    }

    public bool IsGrowingEntityStorage => HostState.IsGrowingStorage;
    public int HostCallbackDepth => HostState.CallbackDepth;

    private const int HostPageSize = 8;

    [InlineArray(HostPageSize)]
    private struct HostSlots
    {
        private HostSlot _element;
    }

    private sealed class HostPage
    {
        public HostSlots Slots;
    }

    private HostPage?[] _hostPages = [];
    private readonly List<IReactiveEntityHost> _hosts = [];
    private readonly List<int> _hostKeys = [];
    private readonly HashSet<int> _initializingHosts = [];
    private IReactiveEntityHost? _closingHost;
    private bool _clearingHosts;
    private Queue<HostRegistration>? _pendingHostReleases;
    private int _hostOperationDepth;
    private bool _hostReleaseScheduled;
    private bool? _hasNoBatchObservers;
    private Delegate?[]? _componentIndexes;

    // Only the split MoveOut/MoveIn API needs to carry changes across calls.
    private Dictionary<Entity, IndexChanges>? _pendingIndexes;

    private bool HostsInUse => HostCallbackDepth != 0 || _clearingHosts || _closingHost != null || _initializingHosts.Count != 0;

    private bool CanReleaseHosts => !HostsInUse && !Dispatcher.IsSending && Dispatcher.PendingAfterSendActionCount == 0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowCannotReleaseHosts()
        => throw new InvalidOperationException("Cannot remove hosts during callbacks, initialization, teardown, or event dispatch.");

    internal void BeginHostCallback() => HostState.CallbackDepth++;

    internal void EndHostCallback(Exception? error)
    {
        HostState.CallbackDepth--;
        FlushHostReleases(error);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Action<Entity, T, T>? FindComponentIndex<T>()
    {
        if (_componentIndexes is not { } indexes) return null;
        var index = InternalComponentIndexer<T>.Index;
        return (uint)index < (uint)indexes.Length ? Unsafe.As<Action<Entity, T, T>>(indexes[index]) : null;
    }

    internal ref Action<Entity, T, T>? ComponentIndex<T>()
    {
        var index = InternalComponentIndexer<T>.Index;
        if (_componentIndexes is null || index >= _componentIndexes.Length) {
            Array.Resize(ref _componentIndexes, index + 1);
        }
        return ref Unsafe.As<Delegate?, Action<Entity, T, T>?>(ref _componentIndexes[index]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TrySet<T>(Entity entity, scoped ref T component, scoped in T value)
    {
        if (entity.GetStateUnchecked().IsLeaving) return false;
        if (FindComponentIndex<T>() is not { } update) {
            component = value;
            return true;
        }

        var previous = component;
        component = value;
        update(entity, previous, component);
        return true;
    }

    internal void StageIndexes(Entity entity, IndexChanges changes)
        => (_pendingIndexes ??= []).Add(entity, changes);

    internal IndexChanges TakeIndexes(Entity entity)
        => _pendingIndexes is not null && _pendingIndexes.Remove(entity, out var changes) ? changes : default;

    internal void BeginHostOperation() => _hostOperationDepth++;

    internal void EndHostOperation(Exception? error)
    {
        _hostOperationDepth--;
        FlushHostReleases(error);
    }

    internal Outcome<Exception> RollbackHost(HostRegistration registration, Outcome<Exception> result)
        => result.Attempt((world: this, registration), static (in item) => {
            (item.world._pendingHostReleases ??= new()).Enqueue(item.registration);
            item.world.FlushHostReleases();
        });

    internal void FlushHostReleases(Exception? error = null)
    {
        if (_pendingHostReleases == null || _hostReleaseScheduled || _hostOperationDepth != 0 || HostsInUse) return;
        _hostReleaseScheduled = true;
        if (Dispatcher.IsSending || Dispatcher.IsFlushingAfterSendActions) {
            Dispatcher.RunAfterSend(() => DrainHostReleases(null));
        }
        else {
            DrainHostReleases(error);
        }
    }

    private void DrainHostReleases(Exception? error)
    {
        var pending = _pendingHostReleases!;
        var result = Outcome<Exception>.Success;
        try {
            while (Dispatcher.PendingAfterSendActionCount == 0 && pending.TryDequeue(out var registration)) {
                result = result.Attempt((world: this, registration), static (in item) =>
                    item.world.ReleaseHost(item.registration.Index, item.registration.Host));
            }
        }
        finally {
            _hostReleaseScheduled = false;
        }
        if (pending.Count == 0) _pendingHostReleases = null;
        else FlushHostReleases();
        if (!result.IsSuccess) {
            if (error != null) result = Outcome<Exception>.Failure(error).Combine(result);
            result.ThrowFailure();
        }
    }

    internal void InvalidateBatchObservers()
    {
        lock (HostState) _hasNoBatchObservers = null;
    }

    internal void UpdateBatchObservers(ref EntityMigrationHandler? handlers, EntityMigrationHandler? value, bool add)
    {
        lock (HostState) {
            var updated = add
                ? (EntityMigrationHandler?)Delegate.Combine(handlers, value)
                : (EntityMigrationHandler?)Delegate.Remove(handlers, value);
            Volatile.Write(ref handlers, updated);
            _hasNoBatchObservers = null;
        }
    }

    internal bool HasNoBatchObservers()
    {
        if (HostCallbackDepth != 0) return false;
        lock (HostState) {
            if (_hasNoBatchObservers is { } cached) return cached;
            foreach (var host in Hosts) {
                if (host is not IWorldEntityHost batch || batch.HasMigrationObservers) {
                    _hasNoBatchObservers = false;
                    return false;
                }
            }
            _hasNoBatchObservers = true;
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IReactiveEntityHost? FindHost(int index)
    {
        var pages = _hostPages;
        var page = (uint)index / HostPageSize;
        return page < pages.Length && pages[page] is { } entry
            ? entry.Slots[(int)((uint)index % HostPageSize)].Host : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetHost<TEntity, THost>([MaybeNullWhen(false)] out WorldEntityHost<TEntity, THost> host)
        where TEntity : struct, IHList
        where THost : notnull, IEntityHost<TEntity>, new()
        => TryGetHost<WorldEntityHost<TEntity, THost>>(out host);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetHost<THost>([MaybeNullWhen(false)] out THost host)
        where THost : class, IReactiveEntityHost
    {
        host = Unsafe.As<THost>(FindHost(WorldEntityHostIndexer<THost>.Index));
        return host is not null;
    }

    public WorldEntityHost<TEntity, THost> AcquireHost<TEntity, THost>()
        where TEntity : struct, IHList
        where THost : notnull, IEntityHost<TEntity>, new()
        => TryGetHost<TEntity, THost>(out var host)
            ? host : AddHost<WorldEntityHost<TEntity, THost>>(static world => new(world));

    public THost AddHost<THost>(Func<World, THost> create)
        where THost : class, IReactiveEntityHost
        => AddHost(create, out _);

    internal THost AddHost<THost>(Func<World, THost> create, out HostRegistration? registration)
        where THost : class, IReactiveEntityHost
    {
        registration = null;
        var index = WorldEntityHostIndexer<THost>.Index;
        if (FindHost(index) is not null) {
            throw new ArgumentException("Host with the same type already exists.");
        }
        if (!IsOwnerThread) ThrowNotOwner();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_clearingHosts || !_initializingHosts.Add(index)) {
            throw new InvalidOperationException("Cannot register a host during its initialization or while clearing hosts.");
        }
        Exception? failure = null;
        try {
            var host = create(this);
            if ((host.World is { } owner && !ReferenceEquals(owner, this))
                || host is IWorldEntityHost { HasForeignStorage: true }) {
                throw new ArgumentException("The host belongs to a different world.", nameof(create));
            }
            if (ReferenceEquals(host, _closingHost) || host.IsClosed) {
                throw new ArgumentException("Cannot register a closing or closed host.", nameof(create));
            }
            var page = index / HostPageSize;
            if (page >= _hostPages.Length) {
                Array.Resize(ref _hostPages, Math.Max(page + 1, _hostPages.Length * 2));
            }
            var entry = _hostPages[page] ??= new HostPage();
            if (host is IWorldEntityHost wrapper) {
                if (wrapper.RegistrationIndex >= 0) throw new ArgumentException("The host is already registered.", nameof(create));
                wrapper.RegistrationIndex = index;
            }
            else {
                WorldHostUtils.Claim(host, this, nameof(create));
            }
            entry.Slots[index % HostPageSize] = (host, _hosts.Count);
            _hostKeys.Add(index);
            _hosts.Add(host);
            registration = new(index, host);
            Version++;
            InvalidateBatchObservers();
            NotifyObservers(OnEntityHostAdded, host, Outcome<Exception>.Success).ThrowIfFailed();
            return host;
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            _initializingHosts.Remove(index);
            FlushHostReleases(failure);
        }
    }

    public bool ReleaseHost<THost>()
        where THost : class, IReactiveEntityHost
        => ReleaseHost(WorldEntityHostIndexer<THost>.Index, null);

    internal bool TryDisposeHost(IReactiveEntityHost host)
    {
        if (_clearingHosts || ReferenceEquals(_closingHost, host)) return false;
        if (host is IWorldEntityHost wrapper) {
            return wrapper.RegistrationIndex >= 0
                && ReleaseHost(wrapper.RegistrationIndex, null, releaseEntities: false);
        }
        for (var i = 0; i < _hosts.Count; i++) {
            if (ReferenceEquals(host, _hosts[i])) return ReleaseHost(_hostKeys[i], null, releaseEntities: false);
        }
        return false;
    }

    private bool ReleaseHost(int hostIndex, IReactiveEntityHost? expectedEmptyHost, bool releaseEntities = true)
    {
        if (!IsOwnerThread) ThrowNotOwner();
        if (FindHost(hostIndex) is not { } host) return false;
        var registration = new HostRegistration(hostIndex, host);
        if (expectedEmptyHost != null && (!ReferenceEquals(host, expectedEmptyHost) || !IsStillEmpty(registration))) {
            return false;
        }
        if (!CanReleaseHosts) ThrowCannotReleaseHosts();
        Exception? failure = null;
        try {
            if (!releaseEntities) {
                _closingHost = host;
                DetachHost(registration, Outcome<Exception>.Success).ThrowIfFailed();
                return true;
            }
            Entity[] entities;
            HostState.CallbackDepth++;
            try {
                entities = host is IEntityRowSource { BatchRows: { } rows }
                    ? rows.Entities.ToArray() : host.ToArray();
            }
            finally {
                HostState.CallbackDepth--;
            }
            if (expectedEmptyHost != null && entities.Length != 0) return false;
            _closingHost = host;
            var result = Outcome<Exception>.Success;
            foreach (var entity in entities) {
                if (ReferenceEquals(entity.Host, host)) {
                    result = result.Attempt((host, entity), static (in item) => item.host.Release(item.entity));
                }
            }
            if (host.Count != 0) {
                result.Combine(Outcome<Exception>.Failure(
                    new InvalidOperationException("Cannot release a host that still contains entities."))).ThrowIfFailed();
            }
            DetachHost(registration, result).ThrowIfFailed();
            return true;
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            _closingHost = null;
            FlushHostReleases(failure);
        }
    }

    public bool ContainsHost<THost>()
        where THost : class, IReactiveEntityHost
        => FindHost(WorldEntityHostIndexer<THost>.Index) is not null;

    public void ClearHosts()
    {
        if (!IsOwnerThread) ThrowNotOwner();
        if (!CanReleaseHosts) ThrowCannotReleaseHosts();

        var hosts = _hosts.ToArray();
        _clearingHosts = true;
        try {
            var result = NotifyObservers(OnClearingHosts, this, Outcome<Exception>.Success);
            _hostPages = [];
            _hostKeys.Clear();
            _hosts.Clear();
            Version++;
            InvalidateBatchObservers();
            foreach (var host in hosts) {
                if (host is IWorldEntityHost wrapper) wrapper.RegistrationIndex = -1;
                result = NotifyObservers(OnEntityHostRemoved, host, result);
                result = result.Attempt(host, static (in detached) => WorldHostUtils.DisposeRegistration(detached));
            }
            result.ThrowIfFailed();
        }
        finally {
            Count = 0;
            _clearingHosts = false;
        }
    }

    public bool IsClosingHost(IReactiveEntityHost host)
        => IsDisposed || _clearingHosts || ReferenceEquals(_closingHost, host);

    public int ClearEmptyHosts()
    {
        if (!IsOwnerThread) ThrowNotOwner();
        if (!CanReleaseHosts) ThrowCannotReleaseHosts();
        var hosts = CollectionsMarshal.AsSpan(_hosts);
        if (hosts.IsEmpty) return 0;
        if (hosts.Length == 1 && hosts[0] is IEntityRowSource { BatchRows: not null } && hosts[0].Count != 0) return 0;
        BeginHostOperation();
        Exception? failure = null;
        try {
            return ClearEmptyHosts(hosts);
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            EndHostOperation(failure);
        }
    }

    private int ClearEmptyHosts(ReadOnlySpan<IReactiveEntityHost> hosts)
    {
        var keys = CollectionsMarshal.AsSpan(_hostKeys);
        if (hosts.Length == 1) {
            var host = hosts[0];
            var key = keys[0];
            return host.Count == 0 ? ReleaseEmptyHosts([new(key, host)]) : 0;
        }

        Span<HostRegistration> buffer = [default, default, default, default];
        var rented = hosts.Length <= buffer.Length ? null : ArrayPool<HostRegistration>.Shared.Rent(hosts.Length);
        var snapshot = rented is null ? buffer[..hosts.Length] : rented.AsSpan(0, hosts.Length);
        try {
            for (var i = 0; i < hosts.Length; i++) snapshot[i] = new(keys[i], hosts[i]);
            var version = Version;
            var count = 0;
            foreach (var registration in snapshot) {
                if ((version == Version || IsRegisteredHost(registration)) && registration.Host.Count == 0) {
                    snapshot[count++] = registration;
                }
            }
            return count == 0 ? 0 : ReleaseEmptyHosts(snapshot[..count]);
        }
        finally {
            if (rented != null) {
                snapshot.Clear();
                ArrayPool<HostRegistration>.Shared.Return(rented);
            }
        }
    }

    private bool IsRegisteredHost(HostRegistration registration)
        => ReferenceEquals(FindHost(registration.Index), registration.Host);

    // A custom Count getter can replace the registration.
    private bool IsStillEmpty(HostRegistration registration)
        => registration.Host.Count == 0 && IsRegisteredHost(registration);

    private Outcome<Exception> DetachHost(HostRegistration registration, Outcome<Exception> result)
    {
        var index = registration.Index;
        ref var slot = ref _hostPages[index / HostPageSize]!.Slots[index % HostPageSize];
        var last = _hosts.Count - 1;
        if (slot.Position != last) {
            var key = _hostKeys[last];
            _hosts[slot.Position] = _hosts[last];
            _hostKeys[slot.Position] = key;
            _hostPages[key / HostPageSize]!.Slots[key % HostPageSize].Position = slot.Position;
        }
        slot = default;
        _hosts.RemoveAt(last);
        _hostKeys.RemoveAt(last);
        if (registration.Host is IWorldEntityHost wrapper) wrapper.RegistrationIndex = -1;
        Version++;
        InvalidateBatchObservers();
        return NotifyObservers(OnEntityHostRemoved, registration.Host, result)
            .Attempt(registration.Host, static (in host) => WorldHostUtils.DisposeRegistration(host));
    }

    private int ReleaseEmptyHosts(ReadOnlySpan<HostRegistration> hosts)
    {
        var result = Outcome<Exception>.Success;
        var removed = 0;
        try {
            foreach (var registration in hosts) {
                if (!IsRegisteredHost(registration) || !IsStillEmpty(registration)) continue;
                _closingHost = registration.Host;
                result = DetachHost(registration, result);
                _closingHost = null;
                removed++;
            }
        }
        catch (Exception error) when (!result.IsSuccess) {
            result.Combine(Outcome<Exception>.Failure(error)).ThrowFailure();
        }
        finally {
            _closingHost = null;
        }
        result.ThrowIfFailed();
        return removed;
    }
}
