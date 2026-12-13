using System.Buffers;
using System.Runtime.CompilerServices;

namespace Sia.Reactors;

public sealed class QuerySubscription : IDisposable, IEntityIndex
{
    private const int InlineEntityCapacity = 16;

    [InlineArray(InlineEntityCapacity)]
    private struct InlineEntities(Entity entity)
    {
        private Entity Element { get; set; } = entity;
    }

    public IReactiveEntityQuery Query { get; }

    private readonly EntityHandler _onAdded;
    private readonly EntityHandler _onRemoved;
    private readonly IndexHandlers _index;
    private readonly EntityHandler _handleAdded;
    private readonly EntityHandler _handleRemoved;
    private readonly EntityMigrationHandler _handleMovedOut;
    private readonly EntityMigrationHandler _handleMovedIn;
    private readonly Action<IReactiveEntityHost> _onHostAdded;
    private readonly Action<IReactiveEntityHost> _onHostRemoved;
    private readonly List<IReactiveEntityHost> _memberHosts = [];
    private ReplayCursor? _activeReplay;
    private HashSet<Entity>? _pendingEntities;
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

    private readonly record struct IndexHandlers(Func<Entity, IndexChange> Add, Func<Entity, IndexChange> Remove);

    internal static QuerySubscription Index(
        IReactiveEntityQuery query, Func<Entity, IndexChange> add, Func<Entity, IndexChange> remove)
        => new(query, null, null, new(add, remove));

    public QuerySubscription(
        IReactiveEntityQuery query, EntityHandler onAdded, EntityHandler onRemoved)
        : this(query, onAdded, onRemoved, default) { }

    private QuerySubscription(
        IReactiveEntityQuery query, EntityHandler? onAdded, EntityHandler? onRemoved, IndexHandlers index)
    {
        Query = query;
        _index = index;
        _onAdded = onAdded ?? (entity => _index.Add(entity).Publish(entity));
        _onRemoved = onRemoved ?? (entity => _index.Remove(entity).Publish(entity));
        _handleAdded = HandleAdded;
        _handleRemoved = HandleRemoved;
        _handleMovedOut = HandleMovedOut;
        _handleMovedIn = HandleMovedIn;
        _onHostAdded = OnHostAdded;
        _onHostRemoved = OnHostRemoved;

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

    private void OnHostAdded(IReactiveEntityHost host)
    {
        using var snapshot = AttachHost(host);
        try {
            if (snapshot.Count != 0) {
                ReplayAdded([snapshot]);
            }
        }
        catch (Exception error) {
            if (_memberHosts.Remove(host)) {
                DetachHost(host, Outcome<Exception>.Failure(error)).ThrowFailure();
            }
            throw;
        }
    }

    private HostSnapshot AttachHost(IReactiveEntityHost host)
    {
        if (_disposed || _memberHosts.Contains(host)) {
            return default;
        }

        _memberHosts.Add(host);

        try {
            if (_index.Add is not null && host is IIndexedEntityHost indexed) {
                indexed.AttachIndex(this);
            }
            else {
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
            _memberHosts.Remove(host);
            return DetachHost(host, Outcome<Exception>.Failure(error)).ThrowFailure<HostSnapshot>();
        }
    }

    private void ReplayAdded(HostSnapshot[] snapshots)
    {
        var first = 0;
        while (first < snapshots.Length && snapshots[first].Count == 0) first++;
        if (first == snapshots.Length) return;

        var cursor = new ReplayCursor(snapshots, _activeReplay) { SnapshotIndex = first };
        _activeReplay = cursor;
        if (_pendingEntities is { } pendingEntities) {
            cursor.AddRemainingEntities(pendingEntities);
        }

        try {
            for (var i = first; i < snapshots.Length; i++) {
                var hostIndex = i;
                cursor.SnapshotIndex = i;
                cursor.EntityIndex = 0;
                foreach (ref readonly var entity in snapshots[i].Entities) {
                    if (_disposed) return;
                    cursor.EntityIndex++;
                    if (_pendingEntities?.Remove(entity) == false
                        || entity.Host is not { } host) {
                        continue;
                    }
                    if ((uint)hostIndex >= (uint)_memberHosts.Count
                        || !ReferenceEquals(host, _memberHosts[hostIndex])) {
                        if (host is not IReactiveEntityHost reactive) continue;
                        hostIndex = _memberHosts.IndexOf(reactive);
                        if (hostIndex < 0) continue;
                    }
                    _onAdded(entity);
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

    private HashSet<Entity>? GetPendingEntities()
    {
        if (_activeReplay is null) {
            return null;
        }
        if (_pendingEntities is null) {
            var pendingEntities = new HashSet<Entity>();
            for (var cursor = _activeReplay; cursor is not null; cursor = cursor.Previous) {
                cursor.AddRemainingEntities(pendingEntities);
            }
            _pendingEntities = pendingEntities;
        }
        return _pendingEntities;
    }

    private void OnHostRemoved(IReactiveEntityHost host)
    {
        if (_disposed || !_memberHosts.Remove(host)) {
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

    IndexChange IEntityIndex.Add(Entity entity, IReactiveEntityHost? source)
    {
        if (_disposed || source is not null && _memberHosts.Contains(source)) return default;
        if (_activeReplay is not null) GetPendingEntities()!.Remove(entity);
        return _index.Add(entity);
    }

    IndexChange IEntityIndex.Remove(Entity entity, IReactiveEntityHost? destination)
    {
        if (_disposed || destination is not null && _memberHosts.Contains(destination)) return default;
        if (_activeReplay is not null) {
            var pending = GetPendingEntities()!;
            if (destination is null ? pending.Remove(entity) : pending.Contains(entity)) return default;
        }
        return _index.Remove(entity);
    }

    private void HandleAdded(Entity entity)
    {
        if (!_disposed) {
            GetPendingEntities()?.Remove(entity);
            _onAdded(entity);
        }
    }

    private void HandleRemoved(Entity entity)
    {
        if (!_disposed && GetPendingEntities()?.Remove(entity) != true) {
            _onRemoved(entity);
        }
    }

    private void HandleMovedOut(Entity entity, IReactiveEntityHost destination)
    {
        if (!_disposed && !_memberHosts.Contains(destination)
            && GetPendingEntities()?.Contains(entity) != true) {
            _onRemoved(entity);
        }
    }

    private void HandleMovedIn(Entity entity, IReactiveEntityHost source)
    {
        if (!_memberHosts.Contains(source)) {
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

    private Outcome<Exception> DetachHost(
        IReactiveEntityHost host,
        Outcome<Exception> result)
    {
        if (_index.Add is not null && host is IIndexedEntityHost indexed) {
            return result.Attempt((indexed, subscription: this),
                static (in item) => item.indexed.DetachIndex(item.subscription));
        }
        var state = (subscription: this, host);
        return result
            .Attempt(state, static (in item) => item.host.OnEntityCreated -= item.subscription._handleAdded)
            .Attempt(state, static (in item) => item.host.OnEntityReleased -= item.subscription._handleRemoved)
            .Attempt(state, static (in item) => item.host.OnEntityMovedIn -= item.subscription._handleMovedIn)
            .Attempt(state, static (in item) => item.host.OnEntityMovedOut -= item.subscription._handleMovedOut);
    }
}
