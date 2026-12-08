using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

public partial class World
{
    internal sealed class HostActivity
    {
        private WeakReference<World>? _world;
        internal int CallbackDepth;
        internal bool IsGrowingStorage { get; private set; }

        internal void AttachWorld(World world)
        {
            if (Volatile.Read(ref _world) is null) {
                Interlocked.CompareExchange(ref _world, new(world), null);
            }
        }

        // An escaped buffer borrows the world while growing storage.
        internal World GetWorld() => _world?.TryGetTarget(out var owner) == true ? owner
            : throw new InvalidOperationException("Cannot grow an entity buffer while its world is being finalized.");

        internal void BeginStorageGrowth()
        {
            IsGrowingStorage = true;
            CallbackDepth++;
        }

        internal void EndStorageGrowth()
        {
            CallbackDepth--;
            IsGrowingStorage = false;
        }
    }

    public event Action<IReactiveEntityHost>? OnEntityHostAdded;
    public event Action<IReactiveEntityHost>? OnEntityHostRemoved;

    public IReadOnlyList<IReactiveEntityHost> Hosts => _hosts.UnsafeRawValues;
    IReadOnlyList<IEntityHost> IEntityQuery.Hosts => _hosts.UnsafeRawValues;

    internal readonly HostActivity HostState = new();
    internal bool IsGrowingEntityStorage => HostState.IsGrowingStorage;
    internal int HostCallbackDepth => HostState.CallbackDepth;

    private readonly SparseSet<IReactiveEntityHost> _hosts = [];
    private readonly HashSet<int> _initializingHosts = [];
    private IReactiveEntityHost? _closingHost;
    private bool _clearingHosts;
    private Queue<Action>? _pendingHostReleases;
    private int _hostOperationDepth;
    private bool _hostReleaseScheduled;
    private bool? _hasNoBatchObservers;

    private bool HostsInUse => HostCallbackDepth != 0 || _clearingHosts || _closingHost != null || _initializingHosts.Count != 0;

    private void EnsureHostsCanBeReleased()
    {
        if (HostsInUse || Dispatcher.IsSending || Dispatcher.PendingAfterSendActionCount != 0) {
            throw new InvalidOperationException("Cannot remove hosts during callbacks, initialization, teardown, or event dispatch.");
        }
    }

    internal void BeginHostCallback() => HostState.CallbackDepth++;

    internal void EndHostCallback(Exception? error)
    {
        HostState.CallbackDepth--;
        FlushHostReleases(error);
    }

    internal void BeginHostOperation() => _hostOperationDepth++;

    internal void EndHostOperation(Exception? error)
    {
        _hostOperationDepth--;
        FlushHostReleases(error);
    }

    internal void ReleaseEmptyHost<THost>(THost? host)
        where THost : class, IReactiveEntityHost
    {
        if (host is null) return;
        (_pendingHostReleases ??= new()).Enqueue(() => {
            if (TryGetHost<THost>(out var current) && ReferenceEquals(current, host) && host.Count == 0) {
                ReleaseHost<THost>(host);
            }
        });
        FlushHostReleases();
    }

    internal void FlushHostReleases(Exception? error = null)
    {
        if (_pendingHostReleases is { } pending) FlushHostReleases(pending, error);
    }

    private void FlushHostReleases(Queue<Action> pending, Exception? error, bool afterSend = false)
    {
        if (_hostOperationDepth != 0 || HostsInUse || _hostReleaseScheduled) return;
        if (Dispatcher.IsSending || Dispatcher.PendingAfterSendActionCount != 0
            || (!afterSend && Dispatcher.IsFlushingAfterSendActions)) {
            _hostReleaseScheduled = true;
            Dispatcher.RunAfterSend(() => {
                _hostReleaseScheduled = false;
                FlushHostReleases(_pendingHostReleases!, null, afterSend: true);
            });
            return;
        }
        _hostReleaseScheduled = true;
        var result = Outcome<Exception>.Success;
        try {
            while (pending.TryDequeue(out var release)) {
                result = result.Attempt(release);
                if (Dispatcher.PendingAfterSendActionCount != 0) break;
            }
        }
        finally {
            _hostReleaseScheduled = false;
        }
        if (pending.Count == 0) _pendingHostReleases = null;
        else FlushHostReleases(pending, null);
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
                if (host is not IWorldBatchHost batch || batch.HasMigrationObservers) {
                    _hasNoBatchObservers = false;
                    return false;
                }
            }
            _hasNoBatchObservers = true;
            return true;
        }
    }

    public bool TryGetHost<TEntity, THost>([MaybeNullWhen(false)] out WorldEntityHost<TEntity, THost> host)
        where TEntity : struct, IHList
        where THost : IEntityHost<TEntity>, new()
    {
        ref var rawHost = ref _hosts.GetValueRefOrNullRef(
            WorldEntityHostIndexer<WorldEntityHost<TEntity, THost>>.Index);
        if (Unsafe.IsNullRef(ref rawHost)) {
            host = null;
            return false;
        }
        host = Unsafe.As<WorldEntityHost<TEntity, THost>>(rawHost);
        return true;
    }

    public WorldEntityHost<TEntity, THost> AcquireHost<TEntity, THost>()
        where TEntity : struct, IHList
        where THost : IEntityHost<TEntity>, new()
        => TryGetHost<TEntity, THost>(out var host)
            ? host : AddHost<WorldEntityHost<TEntity, THost>>(static world => new(world));

    public THost AddHost<THost>(Func<World, THost> create)
        where THost : IReactiveEntityHost
    {
        ArgumentNullException.ThrowIfNull(create);
        var index = WorldEntityHostIndexer<THost>.Index;
        if (_hosts.ContainsKey(index)) {
            throw new ArgumentException("Host with the same type already exists.");
        }
        EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_clearingHosts || !_initializingHosts.Add(index)) {
            throw new InvalidOperationException("Cannot register a host during its initialization or while clearing hosts.");
        }
        Exception? failure = null;
        try {
            var host = create(this);
            IReactiveEntityHost registered = host;
            ArgumentNullException.ThrowIfNull(registered, nameof(host));
            _hosts.Add(index, registered);
            Version++;
            InvalidateBatchObservers();
            NotifyObservers(OnEntityHostAdded, registered, Outcome<Exception>.Success).ThrowIfFailed();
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
        where THost : IEntityHost
        => ReleaseHost<THost>(null);

    private bool ReleaseHost<THost>(IReactiveEntityHost? expectedEmptyHost)
        where THost : IEntityHost
    {
        EnsureOwnerThread();
        var hostIndex = WorldEntityHostIndexer<THost>.Index;
        if (!_hosts.TryGetValue(hostIndex, out var host)) return false;
        if (expectedEmptyHost != null && !ReferenceEquals(host, expectedEmptyHost)) return false;
        EnsureHostsCanBeReleased();
        Exception? failure = null;
        try {
            Entity[] entities;
            HostState.CallbackDepth++;
            try {
                entities = host is IWorldBatchHost { IsExactArrayHost: true }
                    ? host.UnsafeGetEntitySpan().ToArray() : host.ToArray();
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
            _hosts.Remove(hostIndex);
            Version++;
            InvalidateBatchObservers();
            result = NotifyObservers(OnEntityHostRemoved, host, result);
            result.Attempt(host, static (in detached) => detached.Dispose()).ThrowIfFailed();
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

    public bool TryGetHost<THost>([MaybeNullWhen(false)] out THost host)
        where THost : IEntityHost
    {
        ref var rawHost = ref _hosts.GetValueRefOrNullRef(WorldEntityHostIndexer<THost>.Index);
        if (Unsafe.IsNullRef(ref rawHost)) {
            host = default;
            return false;
        }
        host = (THost)rawHost;
        return true;
    }

    public bool ContainsHost<THost>()
        where THost : IEntityHost
        => _hosts.ContainsKey(WorldEntityHostIndexer<THost>.Index);

    /// <summary>Detaches and disposes all hosts. Observers receive one host-removal notification per host.
    /// Use <see cref="ReleaseHost{THost}()"/> to also dispatch individual entity removals.</summary>
    public void ClearHosts()
    {
        if (!IsDisposed) {
            EnsureOwnerThread();
        }
        EnsureHostsCanBeReleased();

        var hosts = _hosts.UnsafeRawValues.ToArray();
        _clearingHosts = true;
        try {
            _hosts.Clear();
            Version++;
            InvalidateBatchObservers();
            var result = Outcome<Exception>.Success;
            foreach (var host in hosts) {
                result = NotifyObservers(OnEntityHostRemoved, host, result);
                result = result.Attempt(host, static (in detached) => detached.Dispose());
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
        EnsureOwnerThread();
        EnsureHostsCanBeReleased();
        var hosts = _hosts.ValueSpan;
        if (hosts.IsEmpty) return 0;
        if (hosts.Length == 1 && hosts[0] is IWorldBatchHost { IsExactArrayHost: true } && hosts[0].Count != 0) return 0;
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
        var keys = _hosts.KeySpan;
        if (hosts.Length == 1) {
            var host = hosts[0];
            var key = keys[0];
            return host.Count == 0 ? ReleaseEmptyHosts([(key, host)]) : 0;
        }

        Span<(int, IReactiveEntityHost)> buffer = [default, default, default, default];
        var rented = hosts.Length <= buffer.Length ? null : ArrayPool<(int, IReactiveEntityHost)>.Shared.Rent(hosts.Length);
        var snapshot = rented is null ? buffer[..hosts.Length] : rented.AsSpan(0, hosts.Length);
        try {
            for (var i = 0; i < hosts.Length; i++) snapshot[i] = (keys[i], hosts[i]);
            var version = Version;
            var count = 0;
            foreach (var (index, host) in snapshot) {
                if ((version == Version || IsRegisteredHost(index, host)) && host.Count == 0) {
                    snapshot[count++] = (index, host);
                }
            }
            return count == 0 ? 0 : ReleaseEmptyHosts(snapshot[..count]);
        }
        finally {
            if (rented != null) {
                snapshot.Clear();
                ArrayPool<(int, IReactiveEntityHost)>.Shared.Return(rented);
            }
        }
    }

    private bool IsRegisteredHost(int index, IReactiveEntityHost host)
        => _hosts.TryGetValue(index, out var current) && ReferenceEquals(current, host);

    private int ReleaseEmptyHosts(ReadOnlySpan<(int Index, IReactiveEntityHost Host)> hosts)
    {
        var result = Outcome<Exception>.Success;
        var removed = 0;
        try {
            foreach (var (index, host) in hosts) {
                if (!IsRegisteredHost(index, host) || host.Count != 0 || !IsRegisteredHost(index, host)) continue;
                _closingHost = host;
                _hosts.Remove(index);
                Version++;
                InvalidateBatchObservers();
                result = NotifyObservers(OnEntityHostRemoved, host, result);
                result = result.Attempt(host, static (in detached) => detached.Dispose());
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
