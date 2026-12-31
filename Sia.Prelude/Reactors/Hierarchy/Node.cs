using System.Collections.Immutable;

namespace Sia.Reactors;

public partial record struct Node<TTag>
{
    public readonly record struct OnIsEnabledChanged(bool Enabled) : IEvent;
    public readonly record struct ChildAdded(Entity Entity) : IEvent;
    public readonly record struct ChildRemoved(Entity Entity) : IEvent;

    public readonly bool IsEnabled => Enabled;

    [Sia]
    public bool IsSelfEnabled { get; set; } = true;

    [Sia]
    public Entity? Parent { get; set; }

    public readonly IReadOnlySet<Entity> Children {
        get {
            if (ActiveChildren is not { } children) return ImmutableHashSet<Entity>.Empty;
            children.Exposed = true;
            return children;
        }
    }

    internal sealed class ChildSet : HashSet<Entity>
    {
        public int Generation { get; private set; }
        public bool Exposed;
        public bool Retiring;

        public bool TryRecycle()
        {
            if (Exposed || Generation == int.MaxValue) return false;
            Generation++;
            return true;
        }
    }

    private int _generation;
    internal bool Enabled = true;
    internal Entity? AttachedParent;
    internal ChildSet? ChildIndex {
        readonly get;
        set {
            field = value;
            _generation = value?.Generation ?? 0;
        }
    }

    internal readonly ChildSet? ActiveChildren
        => ChildIndex is { } children && children.Generation == _generation ? children : null;

    public Node() {}

    public Node(Entity? parent) => Parent = parent;
}
