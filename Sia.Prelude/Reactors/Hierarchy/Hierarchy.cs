using System.Runtime.CompilerServices;

namespace Sia.Reactors;

public class Hierarchy<TTag> : ReactorBase<TypeUnion<Node<TTag>>>
{
    public IReadOnlySet<Entity> Root => _root;

    private readonly HashSet<Entity> _root = [];
    private readonly Dictionary<Entity, Node<TTag>.ChildSet> _children = [];
    private readonly Stack<Node<TTag>.ChildSet> _childrenPool = new();

    private List<(Entity Entity, bool Enabled)>? _changes;
    private Func<Entity, Entity, bool>? _commitRemoval;

    public override void OnInitialize(World world)
    {
        base.OnInitialize(world);

        Listen((Entity entity, in Node<TTag>.SetParent cmd) => {
            ref var node = ref entity.Get<Node<TTag>>();
            if (entity.GetStateUnchecked().Releasing) node.Parent = node._attachedParent;
            else Attach(entity, ref node);
        });

        Listen((Entity entity, in Node<TTag>.SetIsSelfEnabled cmd) => UpdateEnabled(entity));
    }

    private void UpdateEnabled(Entity entity)
    {
        ref var node = ref entity.Get<Node<TTag>>();
        var enabled = node.IsSelfEnabled && (node._attachedParent is not { } parent || parent.Get<Node<TTag>>().IsEnabled);
        if (node.IsEnabled == enabled) return;

        var changes = _changes ??= [];
        var start = changes.Count;
        var result = Outcome<Exception>.Success;
        try {
            Apply(entity, ref node, enabled);
            for (var i = start; i < changes.Count; i++) {
                var (target, value) = changes[i];
                if (!target.IsValid || !target.Contains<Node<TTag>>() || target.Get<Node<TTag>>().IsEnabled != value) continue;
                result = result.Attempt((World, target, value), static (in item) =>
                    item.World.Send(item.target, new Node<TTag>.OnIsEnabledChanged(item.value)));
            }
        }
        finally {
            changes.RemoveRange(start, changes.Count - start);
        }
        result.ThrowIfFailed();

        void Apply(Entity current, ref Node<TTag> currentNode, bool value)
        {
            currentNode._enabled = value;
            changes.Add((current, value));
            if (currentNode._children is not { } children || children.Generation != currentNode._generation) return;
            foreach (var child in children) {
                ref var childNode = ref child.Get<Node<TTag>>();
                var childEnabled = value && childNode.IsSelfEnabled;
                if (childNode.IsEnabled != childEnabled) Apply(child, ref childNode, childEnabled);
            }
        }
    }

    protected override QuerySubscription Subscribe(IReactiveEntityQuery query)
        => QuerySubscription.Index(query, new Nodes(this));

    private readonly struct Nodes(Hierarchy<TTag> owner) : IEntityIndex
    {
        public IndexChange Add(Entity entity, IReactiveEntityHost? source)
        {
            ref var node = ref entity.Get<Node<TTag>>();
            if (node._children != null && !owner._children.ContainsKey(entity)) {
                node._children = null;
                node._generation = 0;
            }
            if (node.Parent == null) {
                node._attachedParent = null;
                owner._root.Add(entity);
                if (node.IsEnabled != node.IsSelfEnabled) owner.UpdateEnabled(entity);
            }
            else {
                owner.Attach(entity, ref node, entering: true);
            }
            return default;
        }

        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
        {
            ref var node = ref entity.Get<Node<TTag>>();
            var parent = node._attachedParent.GetValueOrDefault();
            if (defer) return new(parent, null, owner._commitRemoval ??= owner.CommitRemoval);
            if (node._children != null) owner.CommitRemoval(entity, parent);
            else if (parent == default) owner._root.Remove(entity);
            else owner.RemoveFromParent(entity, parent);
            return default;
        }
    }

    public override void OnUninitialize(World world)
    {
        EnsureRegistration(world);
        _root.Clear();
        foreach (var (parent, children) in _children) {
            foreach (var child in children) {
                if (child.IsValid && child.Contains<Node<TTag>>()) child.Get<Node<TTag>>()._attachedParent = null;
            }
            children.Clear();
            if (parent.IsValid && parent.Contains<Node<TTag>>()) parent.Get<Node<TTag>>()._children = null;
        }
        _children.Clear();
        base.OnUninitialize(world);
    }

    private void Attach(Entity entity, ref Node<TTag> node, bool entering = false)
    {
        var previous = entering ? null : node._attachedParent;
        var parent = node.Parent;
        ref var parentNode = ref Unsafe.NullRef<Node<TTag>>();
        if (parent is { } target) {
            var host = target.Host;
            var foreign = host != null && host.World != World;
            if (!foreign && host != null && !target.GetStateUnchecked().IsLeaving
                && !(host is IReactiveEntityHost reactive && World.IsClosingHost(reactive))) {
                parentNode = ref target.GetOrNullRef<Node<TTag>>();
            }
            if (!foreign && Unsafe.IsNullRef(ref parentNode)) {
                node.Parent = parent = null;
            }
            else if (foreign || target == entity || node._children is { Count: > 0 } && IsDescendant(target, entity)) {
                node.Parent = node._attachedParent = previous;
                if (previous == null) _root.Add(entity);
                throw new ArgumentException(foreign ? "The entity belongs to a different world."
                    : "The parent would create a cycle.", nameof(target));
            }
        }

        node._attachedParent = parent;
        var members = _root;
        var added = false;
        if (parent is { } current) {
            if (!entering && previous == null) _root.Remove(entity);
            if (!_children.TryGetValue(current, out var children)) {
                children = _childrenPool.TryPop(out var pooled) ? pooled : [];
                _children.Add(current, children);
                parentNode._children = children;
            }
            if (children.Count == 0) parentNode._generation = children.Generation;
            added = children.Add(entity);
            if (previous == null && node.IsEnabled == (node.IsSelfEnabled && parentNode.IsEnabled)) {
                if (added) World.Send(current, new Node<TTag>.ChildAdded(entity));
                return;
            }
            members = children;
        }
        else {
            _root.Add(entity);
            if (previous == null) {
                UpdateEnabled(entity);
                return;
            }
        }

        var result = Outcome<Exception>.Success;
        if (previous is { } prior && prior != parent) {
            result = result.Attempt((owner: this, entity, prior),
                static (in item) => item.owner.RemoveFromParent(item.entity, item.prior));
        }
        if (added && parent is { } attached && (previous == null ||
            _children.TryGetValue(attached, out var live) && live.Contains(entity))) {
            result = result.Attempt((World, attached, entity), static (in item) =>
                item.World.Send(item.attached, new Node<TTag>.ChildAdded(item.entity)));
        }
        if (members.Contains(entity)) {
            result = result.Attempt((owner: this, entity), static (in item) => item.owner.UpdateEnabled(item.entity));
        }
        result.ThrowIfFailed();
    }

    private bool IsDescendant(Entity current, Entity ancestor)
    {
        while (current.Get<Node<TTag>>()._attachedParent is { } parent &&
            _children.TryGetValue(parent, out var children) && children.Contains(current)) {
            if (parent == ancestor) return true;
            if (!parent.IsValid || !parent.Contains<Node<TTag>>()) return false;
            current = parent;
        }
        return false;
    }

    private bool CommitRemoval(Entity entity, Entity parent)
    {
        var result = Outcome<Exception>.Success;
        if (_children.TryGetValue(entity, out var children)) children.Retiring = true;
        if (parent == default) {
            _root.Remove(entity);
        }
        else {
            result = result.Attempt((owner: this, entity, parent),
                static (in item) => item.owner.RemoveFromParent(item.entity, item.parent));
        }

        if (children != null) {
            foreach (var child in children) {
                if (!child.IsValid || !child.Contains<Node<TTag>>() || child.Get<Node<TTag>>().Parent != entity) continue;
                try {
                    child.Destroy();
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                    if (child.IsValid && child.Contains<Node<TTag>>() && child.Get<Node<TTag>>().Parent == entity) {
                        child.Get<Node<TTag>>().Parent = null;
                        result = result.Attempt((owner: this, child),
                            static (in item) => item.owner.Attach(item.child, ref item.child.Get<Node<TTag>>(), entering: true));
                    }
                }
            }
            _children.Remove(entity);
            children.Clear();
            children.Retiring = false;
            ReturnChildren(children);
        }
        result.ThrowIfFailed();
        return false;
    }

    private void ReturnChildren(Node<TTag>.ChildSet children)
    {
        if (children.Exposed || children.Generation == int.MaxValue) return;
        children.Generation++;
        _childrenPool.Push(children);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveFromParent(Entity entity, Entity parent)
    {
        if (!_children.TryGetValue(parent, out var children) || !children.Remove(entity)) return;
        if (children.Retiring) {
            if (!parent.IsValid || !parent.Contains<Node<TTag>>()) return;
        }
        else if (children.Count == 0) {
            if (children.Exposed || children.Generation == int.MaxValue) {
                _children.Remove(parent);
                parent.Get<Node<TTag>>()._children = null;
            }
            else children.Generation++;
        }
        if (!World.IsDisposed) World.Send(parent, new Node<TTag>.ChildRemoved(entity));
    }
}
