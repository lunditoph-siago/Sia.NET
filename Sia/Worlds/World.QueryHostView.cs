using System.Collections;

namespace Sia;

public partial class World
{
    private sealed class QueryHostView : IReadOnlyList<IReactiveEntityHost>, ICollection
    {
        private World? _world;
        private IReactiveEntityHost[]? _matches;
        private Enumerator? _emptyEnumerator;

        public int Count {
            get => _world?._hosts.Count ?? field;
            private set;
        }

        public int Version {
            get => _world?.Version ?? field;
            private set;
        }

        public int EntityCount {
            get {
                var count = 0;
                if (_world is { } world) {
                    var hosts = world._hosts.UnsafeRawValues;
                    for (var i = 0; i < hosts.Count && _world is not null; i++) {
                        count += hosts[i].Count;
                    }
                }
                else {
                    var version = Version;
                    foreach (var host in _matches.AsSpan(0, Count)) {
                        count += host.Count;
                        if (Version != version) throw new InvalidOperationException("The host collection changed.");
                    }
                }
                return count;
            }
        }

        public IReactiveEntityHost this[int index] {
            get {
                if (_world is { } world) return world._hosts.UnsafeRawValues[index];
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                return _matches![index];
            }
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
            var index = Array.IndexOf(_matches, host, 0, Count);
            if (index < 0) return false;
            var last = Count - 1;
            Array.Copy(_matches, index + 1, _matches, index, last - index);
            _matches[last] = null!;
            Count = last;
            Version++;
            return true;
        }

        public void Detach()
        {
            Version++;
            _world = null;
            if (_matches is not null) _matches = [];
            Count = 0;
            _emptyEnumerator = null;
        }

        public IEnumerator<IReactiveEntityHost> GetEnumerator()
        {
            if (Count != 0) return new Enumerator(this);
            if (_world is null) {
                return _matches is null ? Enumerator.Empty : Enumerable.Empty<IReactiveEntityHost>().GetEnumerator();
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
            if (_world is { } world) ((ICollection)world._hosts.UnsafeRawValues).CopyTo(array, index);
            else Array.Copy(_matches ?? [], 0, array, index, Count);
        }

        private sealed class Enumerator(QueryHostView? hosts) : IEnumerator<IReactiveEntityHost>
        {
            public static readonly Enumerator Empty = new(null);
            public readonly int Version = hosts?.Version ?? 0;
            private int _index;

            public IReactiveEntityHost Current { get; private set; } = null!;
            object IEnumerator.Current => Current
                ?? throw new InvalidOperationException("The enumerator does not have a current host.");
            public void Dispose() { }

            public bool MoveNext()
            {
                if (hosts is null) return false;
                if (Version != hosts.Version) throw new InvalidOperationException("The host collection changed.");
                if (_index < hosts.Count) {
                    Current = hosts[_index++];
                    return true;
                }
                Current = null!;
                return false;
            }

            public void Reset()
            {
                if (hosts is null) return;
                if (Version != hosts.Version) throw new InvalidOperationException("The host collection changed.");
                _index = 0;
                Current = null!;
            }
        }
    }
}
