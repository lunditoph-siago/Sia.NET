using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia.Reactors;

public class QuerySubscription : IDisposable, IEntityRemovalObserver
{
    private const int InlineEntityCapacity = 16;

    [InlineArray(InlineEntityCapacity)]
    private struct InlineEntities(Entity entity)
    {
        private Entity Element { get; set; } = entity;
    }

    public IReactiveEntityQuery Query { get; }

    private (EntityHandler Added, EntityHandler Removed) _handlers;
    private EntityHandler? _handleAdded;
    private EntityHandler? _handleRemoved;
    private EntityMigrationHandler? _handleMovedOut;
    private EntityMigrationHandler? _handleMovedIn;
    private readonly Action<IReactiveEntityHost> _onHostAdded;
    private readonly Action<IReactiveEntityHost> _onHostRemoved;
    private readonly List<IReactiveEntityHost> _memberHosts = [];
    private ReplayCursor? _activeReplay;
    private HashSet<Entity>? _pendingEntities;
    private readonly bool _customOnly;
    private bool _disposed;

    private readonly record struct HostSnapshot(
        IReactiveEntityHost Host, Entity[]? Buffer = null, int Count = 0) : IDisposable
    {
        public ReadOnlySpan<Entity> Entities => Buffer.AsSpan(0, Count);

        public void Dispose()
        {
            if (Buffer is not null) {
                ArrayPool<Entity>.Shared.Return(Buffer, clearArray: true);
            }
        }
    }

    private sealed class ReplayCursor(HostSnapshot[] snapshots, ReplayCursor? previous)
    {
        public HostSnapshot[] Snapshots { get; } = snapshots;
        public ReplayCursor? Previous { get; } = previous;
        public int SnapshotIndex;
        public int EntityIndex;

        public void AddRemainingEntities(HashSet<Entity> pendingEntities)
        {
            for (var index = SnapshotIndex; index < Snapshots.Length; index++) {
                var entities = Snapshots[index].Entities;
                var startIndex = index == SnapshotIndex ? EntityIndex : 0;
                for (var entityIndex = startIndex; entityIndex < entities.Length; entityIndex++) {
                    pendingEntities.Add(entities[entityIndex]);
                }
            }
        }
    }

    internal static QuerySubscription Index<THandler>(IReactiveEntityQuery query, THandler handler, bool customOnly = false)
        where THandler : struct, IEntityIndex
        => new QueryIndex<THandler>(query, handler, customOnly);

    public QuerySubscription(
        IReactiveEntityQuery query, EntityHandler onAdded, EntityHandler onRemoved)
        : this(query) => Attach(onAdded, onRemoved);

    private QuerySubscription(IReactiveEntityQuery query, bool customOnly = false)
    {
        Query = query;
        _customOnly = customOnly;
        _onHostAdded = OnHostAdded;
        _onHostRemoved = OnHostRemoved;
    }

    private void Attach(EntityHandler onAdded, EntityHandler onRemoved)
    {
        _handlers = (onAdded, onRemoved);
        try {
            Query.OnEntityHostAdded += _onHostAdded;
            Query.OnEntityHostRemoved += _onHostRemoved;
            ReplayExistingHosts();
        }
        catch (Exception error) {
            Outcome<Exception>.Failure(error)
                .Attempt(Dispose)
                .ThrowFailure();
        }
    }

    private void ReplayExistingHosts()
    {
        var hosts = Query.Hosts;
        var count = hosts.Count;
        if (count == 0) return;

        _memberHosts.EnsureCapacity(count);
        var snapshots = new HostSnapshot[count];
        for (var i = 0; i < count; i++) {
            snapshots[i] = new(hosts[i]);
        }
        try {
            foreach (ref var snapshot in snapshots.AsSpan()) {
                snapshot = AttachHost(snapshot.Host);
            }
            ReplayAdded(snapshots);
        }
        finally {
            foreach (var snapshot in snapshots) {
                snapshot.Dispose();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int IndexOfHost(IReactiveEntityHost host)
    {
        var hosts = CollectionsMarshal.AsSpan(_memberHosts);
        for (var i = 0; i < hosts.Length; i++) {
            if (ReferenceEquals(hosts[i], host)) return i;
        }
        return -1;
    }

    private bool UntrackHost(IReactiveEntityHost host)
    {
        var index = IndexOfHost(host);
        if (index < 0) return false;
        _memberHosts.RemoveAt(index);
        return true;
    }

    private void OnHostAdded(IReactiveEntityHost host)
    {
        using var snapshot = AttachHost(host);
        try {
            if (snapshot.Count != 0) {
                ReplayAdded([snapshot]);
            }
        }
        catch (Exception error) {
            if (UntrackHost(host)) {
                DetachHost(host, Outcome<Exception>.Failure(error)).ThrowFailure();
            }
            throw;
        }
    }

    private HostSnapshot AttachHost(IReactiveEntityHost host)
    {
        if (_disposed || IndexOfHost(host) >= 0) {
            return default;
        }

        _memberHosts.Add(host);

        try {
            if (this is IEntityIndex index && host is IIndexedEntityHost indexed && UseIndex(host)) {
                indexed.AttachIndex(index);
            }
            else {
                _handleAdded ??= HandleAdded;
                _handleRemoved ??= HandleRemoved;
                _handleMovedIn ??= HandleMovedIn;
                _handleMovedOut ??= HandleMovedOut;

                host.OnEntityCreated += _handleAdded;
                host.OnEntityReleased += _handleRemoved;
                host.OnEntityMovedIn += _handleMovedIn;
                host.OnEntityMovedOut += _handleMovedOut;
            }

            var entities = host.UnsafeGetEntitySpan();
            if (entities.IsEmpty) return default;
            var buffer = ArrayPool<Entity>.Shared.Rent(entities.Length);
            entities.CopyTo(buffer);
            return new(host, buffer, entities.Length);
        }
        catch (Exception error) {
            UntrackHost(host);
            return DetachHost(host, Outcome<Exception>.Failure(error)).ThrowFailure<HostSnapshot>();
        }
    }

    private void ReplayAdded(HostSnapshot[] snapshots)
    {
        var first = 0;
        while (first < snapshots.Length && snapshots[first].Count == 0) first++;
        if (first == snapshots.Length) return;

        // A pending release still notifies new subscribers, but must not claim an index key.
        var cursor = new ReplayCursor(snapshots, _activeReplay) { SnapshotIndex = first };
        _activeReplay = cursor;
        if (_pendingEntities is { } pendingEntities) {
            cursor.AddRemainingEntities(pendingEntities);
        }

        try {
            for (var i = first; i < snapshots.Length; i++) {
                var cutoff = this is IEntityIndex && UseIndex(snapshots[i].Host)
                    ? EntityState.ReleaseStatus.Pending : EntityState.ReleaseStatus.Notifying;
                var hostIndex = i;
                cursor.SnapshotIndex = i;
                cursor.EntityIndex = 0;
                foreach (ref readonly var entity in snapshots[i].Entities) {
                    if (_disposed) return;
                    cursor.EntityIndex++;
                    if (_pendingEntities?.Remove(entity) == false
                        || entity.Host is not { } host || entity.GetStateUnchecked().Release >= cutoff) {
                        continue;
                    }
                    if ((uint)hostIndex >= (uint)_memberHosts.Count
                        || !ReferenceEquals(host, _memberHosts[hostIndex])) {
                        if (host is not IReactiveEntityHost reactive) continue;
                        hostIndex = IndexOfHost(reactive);
                        if (hostIndex < 0) continue;
                    }
                    _handlers.Added(entity);
                }
            }
        }
        catch {
            if (_pendingEntities is { } pending) {
                foreach (var snapshot in snapshots) {
                    foreach (var entity in snapshot.Entities) {
                        pending.Remove(entity);
                    }
                }
            }
            throw;
        }
        finally {
            _activeReplay = cursor.Previous;
            if (_activeReplay is null) {
                _pendingEntities = null;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private HashSet<Entity>? GetPendingEntities()
    {
        if (_activeReplay is not { } replay) return null;
        return _pendingEntities ??= Collect(replay);

        static HashSet<Entity> Collect(ReplayCursor first)
        {
            var pending = new HashSet<Entity>();
            for (var cursor = first; cursor is not null; cursor = cursor.Previous) {
                cursor.AddRemainingEntities(pending);
            }
            return pending;
        }
    }

    private void OnHostRemoved(IReactiveEntityHost host)
    {
        if (_disposed || !UntrackHost(host)) {
            return;
        }

        var result = DetachHost(host, Outcome<Exception>.Success);
        Entity[]? rented = null;
        try {
            var entities = host.UnsafeGetEntitySpan();
            InlineEntities inline = new(default);
            Span<Entity> buffer = inline;
            var snapshot = entities.Length <= InlineEntityCapacity
                ? buffer[..entities.Length]
                : (rented = ArrayPool<Entity>.Shared.Rent(entities.Length)).AsSpan(0, entities.Length);
            entities.CopyTo(snapshot);

            foreach (var entity in snapshot) {
                if (ReferenceEquals(entity.Host, host)) {
                    result = result.Attempt((subscription: this, entity),
                        static (in item) => item.subscription.HandleRemoved(item.entity));
                }
            }
        }
        catch (Exception error) {
            result = result.Combine(Outcome<Exception>.Failure(error));
        }
        finally {
            if (rented != null) {
                ArrayPool<Entity>.Shared.Return(rented, clearArray: true);
            }
        }
        result.ThrowIfFailed();
    }

    private sealed class QueryIndex<THandler> : QuerySubscription, IEntityIndex
        where THandler : struct, IEntityIndex
    {
        private readonly THandler _handler;

        public QueryIndex(IReactiveEntityQuery query, THandler handler, bool customOnly) : base(query, customOnly)
        {
            _handler = handler;
            Attach(
                entity => _handler.Add(entity, null).Publish(entity),
                entity => _handler.Remove(entity, null, false).Publish(entity));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IndexChange Add(Entity entity, IReactiveEntityHost? source)
        {
            if (_disposed || source is not null && IndexOfHost(source) >= 0) return default;
            GetPendingEntities()?.Remove(entity);
            return _handler.Add(entity, source);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
        {
            if (_disposed || destination is not null && IndexOfHost(destination) >= 0) return default;
            if (GetPendingEntities() is { } pending) {
                if (destination is null ? pending.Remove(entity) : pending.Contains(entity)) return default;
            }
            return _handler.Remove(entity, destination, defer);
        }
    }

    private void HandleAdded(Entity entity)
    {
        if (!_disposed && entity.Host is IReactiveEntityHost host && IndexOfHost(host) >= 0) {
            GetPendingEntities()?.Remove(entity);
            _handlers.Added(entity);
        }
    }

    private void HandleRemoved(Entity entity)
    {
        if (!_disposed && GetPendingEntities()?.Remove(entity) != true) {
            _handlers.Removed(entity);
        }
    }

    private void HandleMovedOut(Entity entity, IReactiveEntityHost destination)
    {
        if (!_disposed && IndexOfHost(destination) < 0
            && GetPendingEntities()?.Contains(entity) != true) {
            _handlers.Removed(entity);
        }
    }

    private void HandleMovedIn(Entity entity, IReactiveEntityHost source)
    {
        if (IndexOfHost(source) < 0) {
            HandleAdded(entity);
        }
    }

    void IEntityRemovalObserver.Restore(Entity entity, IReactiveEntityHost? destination, Delegate notification)
    {
        if (destination == null) {
            if (notification.Equals(_handleRemoved)) HandleAdded(entity);
        }
        else if (notification.Equals(_handleMovedOut) && IndexOfHost(destination) < 0
            && GetPendingEntities()?.Contains(entity) != true) {
            HandleAdded(entity);
        }
    }

    public void Dispose()
    {
        if (_disposed) {
            return;
        }
        _disposed = true;

        var result = Outcome<Exception>.Success
            .Attempt(this, static (in subscription) => subscription.Query.OnEntityHostAdded -= subscription._onHostAdded)
            .Attempt(this, static (in subscription) => subscription.Query.OnEntityHostRemoved -= subscription._onHostRemoved);
        foreach (var host in _memberHosts) {
            result = DetachHost(host, result);
        }
        _memberHosts.Clear();
        _pendingEntities?.Clear();
        _pendingEntities = null;
        result.ThrowIfFailed();
    }

    private bool UseIndex(IReactiveEntityHost host)
        => !_customOnly || host is IEntityRowSource { FixedRows: null };

    private Outcome<Exception> DetachHost(
        IReactiveEntityHost host,
        Outcome<Exception> result)
    {
        if (this is IEntityIndex index && host is IIndexedEntityHost indexed && UseIndex(host)) {
            return result.Attempt((indexed, index),
                static (in item) => item.indexed.DetachIndex(item.index));
        }
        var state = (subscription: this, host);
        return result
            .Attempt(state, static (in item) => item.host.OnEntityCreated -= item.subscription._handleAdded)
            .Attempt(state, static (in item) => item.host.OnEntityReleased -= item.subscription._handleRemoved)
            .Attempt(state, static (in item) => item.host.OnEntityMovedIn -= item.subscription._handleMovedIn)
            .Attempt(state, static (in item) => item.host.OnEntityMovedOut -= item.subscription._handleMovedOut);
    }
}
