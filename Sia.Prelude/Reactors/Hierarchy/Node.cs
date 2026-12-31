using System.Collections.Immutable;

namespace Sia.Reactors;

public partial record struct Node<TTag>
{
    public readonly record struct OnIsEnabledChanged(bool Enabled) : IEvent;
    public readonly record struct ChildAdded(Entity Entity) : IEvent;
    public readonly record struct ChildRemoved(Entity Entity) : IEvent;

    public readonly bool IsEnabled => _enabled;

    [Sia]
    public bool IsSelfEnabled { get; set; } = true;

    [Sia]
    public Entity? Parent {
        readonly get => _parent;
        set => _parent = value;
    }

    public readonly IReadOnlySet<Entity> Children {
        get {
            if (_children is not { } children || children.Generation != _generation) return ImmutableHashSet<Entity>.Empty;
            children.Exposed = true;
            return children;
        }
    }

    internal sealed class ChildSet : HashSet<Entity>
    {
        public int Generation;
        public bool Exposed;
        public bool Retiring;
    }

    internal bool _enabled = true;
    internal int _generation;
    private Entity? _parent;
    internal Entity? _attachedParent;
    internal ChildSet? _children;

    public Node() {}

    public Node(Entity? parent)
    {
        _parent = parent;
    }
}
