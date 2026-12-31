using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

public partial class World
{
    public sealed class EntityQuery : IReactiveEntityQuery
    {
        public event Action<IReactiveEntityHost>? OnEntityHostAdded;
        public event Action<IReactiveEntityHost>? OnEntityHostRemoved;

        public int Count => _hosts.EntityCount;
        public int Version => _hosts.Version;
        public World World { get; private set; }
        public IEntityMatcher Matcher { get; private set; }
        public IReadOnlyList<IReactiveEntityHost> Hosts => _hosts;
        IReadOnlyList<IEntityHost> IEntityQuery.Hosts => _hosts;

        private readonly QueryHostView _hosts;
        private readonly bool _cached;
        private readonly Action<IReactiveEntityHost> _onHostAdded;
        private readonly Action<IReactiveEntityHost> _onHostRemoved;
        private readonly Action<World> _onWorldDisposed;
        private bool _awaitingFirstHost;

        internal EntityQuery(World world, IEntityMatcher matcher, bool cached)
        {
            World = world;
            Matcher = matcher;
            _cached = cached;

            _hosts = new QueryHostView(world, matcher);
            _awaitingFirstHost = _hosts.Count == 0;

            if (cached) world._queries.Add(matcher, this);
            _onHostAdded = HandleHostAdded;
            _onHostRemoved = HandleHostRemoved;
            _onWorldDisposed = DetachFromWorld;
            world.OnEntityHostAdded += _onHostAdded;
            world.OnEntityHostRemoved += _onHostRemoved;
            world.OnDisposed += _onWorldDisposed;
        }

        private void HandleHostAdded(IReactiveEntityHost host)
        {
            if (Matcher?.Match(host) != true || World is null) {
                return;
            }

            _hosts.Add(host);
            _awaitingFirstHost = false;
            NotifyObservers(OnEntityHostAdded, host, Outcome<Exception>.Success).ThrowIfFailed();
        }

        private void HandleHostRemoved(IReactiveEntityHost host)
        {
            if (World is null || _awaitingFirstHost || !_hosts.Remove(host)) return;

            NotifyObservers(OnEntityHostRemoved, host, Outcome<Exception>.Success).ThrowIfFailed();
        }

        public void Dispose()
        {
            if (!_cached && World is { } world) DetachFromWorld(world);
        }

        private void DetachFromWorld(World world)
        {
            if (World is null) return;
            _hosts.Version++;

            if (_cached) world._queries.Remove(Matcher);
            world.OnEntityHostAdded -= _onHostAdded;
            world.OnEntityHostRemoved -= _onHostRemoved;
            world.OnDisposed -= _onWorldDisposed;

            _hosts.Detach();
            OnEntityHostAdded = null;
            OnEntityHostRemoved = null;
            World = null!;
            Matcher = null!;
        }
    }

    private sealed class AnyQuery(World world) : IReactiveEntityQuery
    {
        public event Action<IReactiveEntityHost>? OnEntityHostAdded {
            add => world.OnEntityHostAdded += value;
            remove => world.OnEntityHostAdded -= value;
        }

        public event Action<IReactiveEntityHost>? OnEntityHostRemoved {
            add => world.OnEntityHostRemoved += value;
            remove => world.OnEntityHostRemoved -= value;
        }

        public int Count {
            get {
                var count = 0;
                var hosts = world.Hosts;
                for (var i = 0; i < hosts.Count; i++) {
                    count += hosts[i].Count;
                }
                return count;
            }
        }

        public int Version => world.Version;
        public IReadOnlyList<IReactiveEntityHost> Hosts => world.Hosts;
        IReadOnlyList<IEntityHost> IEntityQuery.Hosts => world.Hosts;

        public void Dispose() {}
    }

    public IReadOnlyDictionary<IEntityMatcher, EntityQuery> Queries => _queries;

    private AnyQuery? _anyQuery;
    internal readonly Dictionary<IEntityMatcher, EntityQuery> _queries = [];
    private readonly HashSet<IEntityMatcher> _initializingQueries = [];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Query<TTypeUnion>(EntityHandler handler)
        where TTypeUnion : ITypeUnion, new()
        => Query(Matchers.From<TTypeUnion>(), handler);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Query(IEntityMatcher matcher, EntityHandler handler)
        => Query(matcher, handler, static (in EntityHandler visit, Entity entity) => visit(entity));

    /// <summary>Visits the hosts present at entry. Callbacks may register hosts for a later traversal.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Query<TData>(IEntityMatcher matcher, in TData data, EntityHandler<TData> handler)
    {
        if (!IsOwnerThread) throw new InvalidOperationException(NotOwnerMessage);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        BeginHostCallback();
        Exception? failure = null;
        try {
            foreach (var host in CollectionsMarshal.AsSpan(_hosts)) {
                if (host.Count != 0 && matcher.Match(host)) {
                    foreach (var entity in host) {
                        handler(data, entity);
                    }
                }
            }
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            EndHostCallback(failure);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IReactiveEntityQuery Query<TTypeUnion>()
        where TTypeUnion : ITypeUnion, new()
        => Query(Matchers.From<TTypeUnion>());

    public IReactiveEntityQuery Query(IEntityMatcher matcher, bool cache = true)
    {
        if (!IsOwnerThread) throw new InvalidOperationException(NotOwnerMessage);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(matcher);
        if (cache && matcher == Matchers.Any) {
            return _anyQuery ??= new(this);
        }
        if (cache && _queries.TryGetValue(matcher, out var cached)) {
            return cached;
        }
        if (!_initializingQueries.Add(matcher)) {
            throw new InvalidOperationException("The same matcher is already creating a query.");
        }

        try {
            return new EntityQuery(this, matcher, cache);
        }
        finally {
            _initializingQueries.Remove(matcher);
        }
    }
}
