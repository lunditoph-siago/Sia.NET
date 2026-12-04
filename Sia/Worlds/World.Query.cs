using System.Collections;
using System.Runtime.CompilerServices;

namespace Sia;

public partial class World
{
    public sealed class EntityQuery : IReactiveEntityQuery
    {
        private sealed class WorldHostView(EntityQuery query) : IReadOnlyList<IReactiveEntityHost>
        {
            private Enumerator? _emptyEnumerator;

            public int Count => query.World?._hosts.Count ?? 0;
            public IReactiveEntityHost this[int index] => (query.World?.Hosts ?? [])[index];

            public IEnumerator<IReactiveEntityHost> GetEnumerator()
            {
                if (query.World is not { } world) return Enumerator.Empty;
                if (world._hosts.Count != 0) return new Enumerator(query);
                if (_emptyEnumerator is null || _emptyEnumerator.Version != world.Version) {
                    _emptyEnumerator = new Enumerator(query);
                }
                return _emptyEnumerator;
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            private sealed class Enumerator(EntityQuery? query) : IEnumerator<IReactiveEntityHost>
            {
                public static readonly Enumerator Empty = new(null);
                public readonly int Version = query?.Version ?? 0;
                private int _index;

                public IReactiveEntityHost Current { get; private set; } = null!;
                object IEnumerator.Current => Current
                    ?? throw new InvalidOperationException("The enumerator does not have a current host.");
                public void Dispose() { }

                public bool MoveNext()
                {
                    if (query is null) return false;
                    if (Version != query.Version) throw new InvalidOperationException("The host collection changed.");
                    var hosts = query.World?._hosts.UnsafeRawValues;
                    if (hosts != null && _index < hosts.Count) {
                        Current = hosts[_index++];
                        return true;
                    }
                    Current = null!;
                    return false;
                }

                public void Reset()
                {
                    if (query is null) return;
                    if (Version != query.Version) throw new InvalidOperationException("The host collection changed.");
                    _index = 0;
                    Current = null!;
                }
            }
        }

        public event Action<IReactiveEntityHost>? OnEntityHostAdded;
        public event Action<IReactiveEntityHost>? OnEntityHostRemoved;

        public int Count {
            get {
                if (_matchedHosts is not null) return CountEntities(_matchedHosts);
                var hosts = World?._hosts.UnsafeRawValues;
                if (hosts is null) return 0;
                var count = 0;
                for (var i = 0; i < hosts.Count && World is not null; i++) {
                    count += hosts[i].Count;
                }
                return count;

                static int CountEntities(List<IReactiveEntityHost> hosts)
                {
                    var count = 0;
                    foreach (var host in hosts) {
                        count += host.Count;
                    }
                    return count;
                }
            }
        }

        public int Version {
            get => _matchedHosts is null && World is { } world ? world.Version : field;
            private set;
        }

        public World World { get; private set; }
        public IEntityMatcher Matcher { get; private set; }
        public IReadOnlyList<IReactiveEntityHost> Hosts { get; }

        IReadOnlyList<IEntityHost> IEntityQuery.Hosts => Hosts;

        private readonly List<IReactiveEntityHost>? _matchedHosts;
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

            if (matcher == Matchers.Any) {
                Hosts = new WorldHostView(this);
                _awaitingFirstHost = world.Hosts.Count == 0;
            }
            else {
                Hosts = _matchedHosts = [];
                var worldVersion = world.Version;
                foreach (var host in world.Hosts) {
                    if (matcher.Match(host)) {
                        _matchedHosts.Add(host);
                    }
                    if (world.Version != worldVersion || world.IsDisposed) {
                        throw new InvalidOperationException("The world's hosts changed while creating a query.");
                    }
                }
            }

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

            if (_matchedHosts is { } hosts) {
                hosts.Add(host);
                Version++;
            }
            _awaitingFirstHost = false;
            NotifyObservers(OnEntityHostAdded, host, Outcome<Exception>.Success).ThrowIfFailed();
        }

        private void HandleHostRemoved(IReactiveEntityHost host)
        {
            if (World is null || _awaitingFirstHost) return;
            if (_matchedHosts is { } hosts) {
                if (!hosts.Remove(host)) return;
                Version++;
            }

            NotifyObservers(OnEntityHostRemoved, host, Outcome<Exception>.Success).ThrowIfFailed();
        }

        public void Dispose()
        {
            if (!_cached && World is { } world) DetachFromWorld(world);
        }

        private void DetachFromWorld(World world)
        {
            if (World is null) return;
            Version++;

            if (_cached) world._queries.Remove(Matcher);
            world.OnEntityHostAdded -= _onHostAdded;
            world.OnEntityHostRemoved -= _onHostRemoved;
            world.OnDisposed -= _onWorldDisposed;

            _matchedHosts?.Clear();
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
    {
        foreach (var host in _hosts.ValueSpan) {
            if (host.Count != 0 && matcher.Match(host)) {
                foreach (var entity in host) {
                    handler(entity);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Query<TData>(IEntityMatcher matcher, in TData data, EntityHandler<TData> handler)
    {
        var hosts = _hosts.UnsafeRawValues;
        for (var i = 0; i != hosts.Count; ++i) {
            var host = hosts[i];
            if (host.Count != 0 && matcher.Match(host)) {
                foreach (var entity in host) {
                    handler(data, entity);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IReactiveEntityQuery Query<TTypeUnion>()
        where TTypeUnion : ITypeUnion, new()
        => Query(Matchers.From<TTypeUnion>());

    public IReactiveEntityQuery Query(IEntityMatcher matcher, bool cache = true)
    {
        EnsureOwnerThread();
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
