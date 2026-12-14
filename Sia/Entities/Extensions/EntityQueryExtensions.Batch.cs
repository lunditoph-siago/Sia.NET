using System.Buffers;
using System.Runtime.CompilerServices;

namespace Sia;

public static partial class EntityQueryExtensions
{
    private const int InlineHostCount = 4;

    private readonly record struct HostSnapshot(IEntityHost Host, int Start, int Count);

    [InlineArray(InlineHostCount)]
    private struct HostSnapshots
    {
        private HostSnapshot _element;
    }

    public static void Add<TComponent>(this IEntityQuery query)
        => query.Add(default(TComponent)!);

    public static void Add<TComponent>(this IEntityQuery query, in TComponent initial)
        => Change(query, new AddComponent<TComponent>(initial));

    public static void Remove<TComponent>(this IEntityQuery query)
        => Change(query, new RemoveComponent<TComponent>());

    private interface IComponentChange
    {
        bool TryApply(EntityBatch batch);
        bool TryApply(IEntityHost host, ReadOnlySpan<Entity> entities);
        void Apply(ReadOnlySpan<Entity> entities);
    }

    private readonly struct AddComponent<T>(T value) : IComponentChange
    {
        public bool TryApply(EntityBatch batch) => batch.TryAdd(value);
        public bool TryApply(IEntityHost host, ReadOnlySpan<Entity> entities) => host.TryAddAll(entities, value);

        public void Apply(ReadOnlySpan<Entity> entities)
        {
            foreach (var entity in entities) entity.Add(value);
        }
    }

    private readonly struct RemoveComponent<T> : IComponentChange
    {
        public bool TryApply(EntityBatch batch) => batch.TryRemove<T>();
        public bool TryApply(IEntityHost host, ReadOnlySpan<Entity> entities) => host.TryRemoveAll<T>(entities);

        public void Apply(ReadOnlySpan<Entity> entities)
        {
            foreach (var entity in entities) entity.Remove<T>();
        }
    }

    private static void Change<T>(IEntityQuery query, T change) where T : struct, IComponentChange
    {
        ArgumentNullException.ThrowIfNull(query);
        var hosts = query.Hosts;
        var hostCount = hosts.Count;
        if (hostCount == 0) return;
        HostSnapshots inline;
        HostSnapshot[]? rented = null;
        scoped Span<HostSnapshot> captured;
        if (hostCount <= InlineHostCount) {
            inline = default;
            captured = inline[..hostCount];
        }
        else {
            rented = ArrayPool<HostSnapshot>.Shared.Rent(hostCount);
            captured = rented.AsSpan(0, hostCount);
        }

        try {
            var (count, directHost) = CaptureHosts(hosts, captured);
            if (count == 0) return;

            if (directHost >= 0 && change.TryApply(new EntityBatch(captured[directHost].Host, count))) return;
            ApplySnapshots(captured, count, directHost, change);
        }
        finally {
            if (rented != null) ArrayPool<HostSnapshot>.Shared.Return(rented, clearArray: true);
        }
    }

    private static (int Count, int DirectHost) CaptureHosts(IReadOnlyList<IEntityHost> hosts, Span<HostSnapshot> snapshots)
    {
        var count = 0;
        var onlyHost = -1;
        var direct = true;
        for (var i = 0; i < snapshots.Length; i++) {
            var host = hosts[i];
            var length = host.Count;
            snapshots[i] = new(host, count, length);
            count = checked(count + length);
            if (host is not IWorldEntityHost { IsExactArrayHost: true }) direct = false;
            if (length != 0) {
                if (onlyHost != -1) direct = false;
                onlyHost = i;
            }
        }
        return (count, direct ? onlyHost : -1);
    }

    private static void ApplySnapshots<T>(ReadOnlySpan<HostSnapshot> snapshots, int count, int directHost, T change)
        where T : struct, IComponentChange
    {
        var entities = ArrayPool<Entity>.Shared.Rent(count);
        try {
            foreach (var snapshot in snapshots) {
                EntityBatch.CopyTo(snapshot.Host, entities.AsSpan(snapshot.Start, snapshot.Count));
            }
            if (directHost >= 0) {
                change.Apply(entities.AsSpan(0, count));
                return;
            }
            foreach (var snapshot in snapshots) {
                if (snapshot.Count == 0) continue;
                var rows = entities.AsSpan(snapshot.Start, snapshot.Count);
                if (!change.TryApply(snapshot.Host, rows)) change.Apply(rows);
            }
        }
        finally {
            ArrayPool<Entity>.Shared.Return(entities, clearArray: true);
        }
    }
}
