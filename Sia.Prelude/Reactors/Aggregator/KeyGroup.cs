using System.Collections;
using System.Collections.Immutable;

namespace Sia.Reactors;

internal sealed class KeyGroup<TId> where TId : notnull
{
    private EntitySet? _members;
    private ProjectionView? _view;

    public TId Id = default!;
    public Entity First;
    public Entity Projection;
    public AggregatorBase<TId>? Owner;
    public long Generation;
    public int Reservations;
    public int Count => _members?.Count ?? (First == default ? 0 : 1);
    public bool IsPrivateSingleton => _members == null && First != default && Reservations == 0;

    public void Add(Entity member)
    {
        if (First == default) {
            First = member;
            _members?.Add(member);
            return;
        }
        GetMembers().Add(member);
    }

    public void Remove(Entity member)
    {
        _members?.Remove(member);
        if (First == member) First = _members is { Count: > 0 } ? _members.First : default;
    }

    private EntitySet GetMembers()
    {
        if (_members is null) {
            _members = new();
            if (First != default) _members.Add(First);
        }
        return _members;
    }

    public IReadOnlySet<Entity> Members {
        get {
            var members = GetMembers();
            members.Exposed = true;
            return members;
        }
    }

    public IReadOnlySet<Entity> ProjectedMembers => _view ??= new(Members);

    public void Unbind()
    {
        if (_view != null) {
            _view.Source = ImmutableHashSet<Entity>.Empty;
            _view = null;
        }
        Generation++;
        Projection = default;
        Owner = null;
    }

    public void Clear()
    {
        Unbind();
        if (_members != null && !_members.TryRecycle()) _members = null;
        First = default;
        Id = default!;
    }

    private sealed class ProjectionView(IReadOnlySet<Entity> source) : IReadOnlySet<Entity>
    {
        public IReadOnlySet<Entity> Source = source;
        public int Count => Source.Count;
        public bool Contains(Entity item) => Source.Contains(item);
        public bool IsProperSubsetOf(IEnumerable<Entity> other) => Source.IsProperSubsetOf(other);
        public bool IsProperSupersetOf(IEnumerable<Entity> other) => Source.IsProperSupersetOf(other);
        public bool IsSubsetOf(IEnumerable<Entity> other) => Source.IsSubsetOf(other);
        public bool IsSupersetOf(IEnumerable<Entity> other) => Source.IsSupersetOf(other);
        public bool Overlaps(IEnumerable<Entity> other) => Source.Overlaps(other);
        public bool SetEquals(IEnumerable<Entity> other) => Source.SetEquals(other);
        public IEnumerator<Entity> GetEnumerator() => Source.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
