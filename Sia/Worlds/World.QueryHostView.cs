using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

public partial class World
{
    private sealed class QueryHostView : IReadOnlyList<IReactiveEntityHost>, ICollection
    {
        private static readonly Enumerator s_detachedEnumerator = new(null);

        private World? _world;
        private IReactiveEntityHost[]? _matches;
        private Enumerator? _emptyEnumerator;

        public int Count {
            get => _world?._hosts.Count ?? field;
            private set;
        }

        public int Version {
            get => _world?.Version ?? field;
            set;
        }

        public int EntityCount {
            get {
                var count = 0;
                if (_world is { } world) {
                    var hosts = world._hosts;
                    for (var i = 0; i < hosts.Count && _world is not null; i++) {
                        count += hosts[i].Count;
                    }
                }
                else {
                    var version = Version;
                    foreach (var host in _matches.AsSpan(0, Count)) {
                        count += host.Count;
                        if (Version != version) ThrowHostsChanged();
                    }
                }
                return count;
            }
        }

        public IReactiveEntityHost this[int index] {
            get {
                var hosts = Items;
                if ((uint)index >= (uint)hosts.Length) throw new ArgumentOutOfRangeException(nameof(index));
                return hosts[index];
            }
        }

        private ReadOnlySpan<IReactiveEntityHost> Items {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _world is { } world
                ? CollectionsMarshal.AsSpan(world._hosts) : new ReadOnlySpan<IReactiveEntityHost>(_matches, 0, Count);
        }

        public QueryHostView(World world, IEntityMatcher matcher)
        {
            if (matcher == Matchers.Any) {
                _world = world;
                return;
            }

            _matches = [];
            var version = world.Version;
            foreach (var host in world.Hosts) {
                if (matcher.Match(host)) Append(host);
                if (world.Version != version || world.IsDisposed) {
                    throw new InvalidOperationException("The world's hosts changed while creating a query.");
                }
            }
        }

        private void Append(IReactiveEntityHost host)
        {
            var count = Count;
            if (count == _matches!.Length) Array.Resize(ref _matches, count == 0 ? 4 : count * 2);
            _matches[count] = host;
            Count = count + 1;
        }

        public void Add(IReactiveEntityHost host)
        {
            if (_matches is null) return;
            Append(host);
            Version++;
        }

        public bool Remove(IReactiveEntityHost host)
        {
            if (_matches is null) return true;
            var matches = _matches.AsSpan(0, Count);
            for (var index = 0; index < matches.Length; index++) {
                if (!ReferenceEquals(matches[index], host)) continue;
                matches[(index + 1)..].CopyTo(matches[index..]);
                matches[^1] = null!;
                Count--;
                Version++;
                return true;
            }
            return false;
        }

        public void Detach()
        {
            _world = null;
            if (_matches is not null) _matches = [];
            Count = 0;
            _emptyEnumerator = null;
        }

        public IEnumerator<IReactiveEntityHost> GetEnumerator()
        {
            if (Count != 0) return new Enumerator(this);
            if (_world is null) {
                return _matches is null ? s_detachedEnumerator : Enumerable.Empty<IReactiveEntityHost>().GetEnumerator();
            }
            if (_emptyEnumerator is null || _emptyEnumerator.Version != Version) {
                _emptyEnumerator = new Enumerator(this);
            }
            return _emptyEnumerator;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        bool ICollection.IsSynchronized => false;
        object ICollection.SyncRoot => this;

        void ICollection.CopyTo(Array array, int index)
        {
            if (_world is { } world) {
                ((ICollection)world._hosts).CopyTo(array, index);
                return;
            }
            if (array is { Rank: not 1 }) throw new ArgumentException("Expected a one-dimensional array.");
            try {
                Array.Copy(_matches ?? [], 0, array!, index, Count);
            }
            catch (ArrayTypeMismatchException) {
                throw new ArgumentException("The destination array cannot hold these hosts.");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [DoesNotReturn]
        private static void ThrowHostsChanged()
            => throw new InvalidOperationException("The host collection changed.");

        private sealed class Enumerator(QueryHostView? hosts) : IEnumerator<IReactiveEntityHost>
        {
            public readonly int Version = hosts?.Version ?? 0;
            private int _index;

            public IReactiveEntityHost Current { get; private set; } = null!;
            object IEnumerator.Current => Current
                ?? throw new InvalidOperationException("The enumerator does not have a current host.");
            public void Dispose() { }

            public bool MoveNext()
            {
                if (hosts is null) return false;
                if (Version != hosts.Version) ThrowHostsChanged();
                var items = hosts.Items;
                var index = _index;
                if ((uint)index < (uint)items.Length) {
                    Current = items[index];
                    _index = index + 1;
                    return true;
                }
                Current = null!;
                return false;
            }

            public void Reset()
            {
                if (hosts is null) return;
                if (Version != hosts.Version) ThrowHostsChanged();
                _index = 0;
                Current = null!;
            }
        }
    }
}
