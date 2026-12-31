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

    protected override QuerySubscription Subscribe(IReactiveEntityQuery query)
    {
        Listen((Entity entity, in Node<TTag>.SetParent cmd) => {
            ref var node = ref entity.Get<Node<TTag>>();
            if (entity.GetStateUnchecked().Releasing) node.Parent = node._attachedParent;
            else Attach(entity, ref node);
        });

        Listen((Entity entity, in Node<TTag>.SetIsSelfEnabled cmd) => UpdateEnabled(entity));
        return QuerySubscription.Index(query, new Nodes(this));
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
            for (var i = 0; i < start; i++) {
                var (target, value) = changes[i];
                if (!target.IsValid || !target.Contains<Node<TTag>>() || target.Get<Node<TTag>>().IsEnabled != value)
                    changes[i] = default;
            }
            for (var i = start; i < changes.Count; i++) {
                var (target, value) = changes[i];
                if (!target.IsValid || !target.Contains<Node<TTag>>() || target.Get<Node<TTag>>().IsEnabled != value) continue;
                result = result.Attempt((World, target, value), static (in item) =>
                    item.World.Send(item.target, new Node<TTag>.OnIsEnabledChanged(item.value)));
            }
        }
        finally {
            if (changes.Count > start) changes.RemoveRange(start, changes.Count - start);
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

    private readonly struct Nodes(Hierarchy<TTag> owner) : IEntityIndex
    {
        public IndexChange Add(Entity entity, IReactiveEntityHost? source)
        {
            ref var node = ref entity.Get<Node<TTag>>();
            if (node._children != null && !owner._children.ContainsKey(entity)) {
                node._children = null;
                node._generation = 0;
            }
            if (node.Parent is not { } parent) {
                node._attachedParent = null;
                owner._root.Add(entity);
                if (node.IsEnabled != node.IsSelfEnabled) owner.UpdateEnabled(entity);
            }
            else if (node._attachedParent != parent || !parent.IsValid || !parent.GetStateUnchecked().Releasing) {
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
        DetachedCascade? pending = null;
        foreach (var (parent, children) in _children) {
            if (children.Retiring || parent.IsValid && parent.GetStateUnchecked().Releasing) {
                (pending ??= new(world)).Capture(parent, _children);
            }
        }
        _changes?.Clear();
        _changes = null;
        _root.Clear();
        foreach (var (parent, children) in _children) {
            if (pending == null || !pending.Branches.ContainsKey(parent)) {
                foreach (var child in children) {
                    if (child.IsValid && child.Contains<Node<TTag>>()) child.Get<Node<TTag>>()._attachedParent = null;
                }
            }
            children.Clear();
            children.Retiring = false;
            if (parent.IsValid && parent.Contains<Node<TTag>>()) parent.Get<Node<TTag>>()._children = null;
        }
        _children.Clear();
        if (pending == null) base.OnUninitialize(world);
        else Outcome<Exception>.Success.Attempt(() => base.OnUninitialize(world)).Attempt(pending.Finish).ThrowIfFailed();
    }

    private sealed class DetachedCascade(World world)
    {
        public readonly Dictionary<Entity, Entity[]> Branches = [];
        private readonly List<Entity> _roots = [];

        public void Capture(Entity parent, Dictionary<Entity, Node<TTag>.ChildSet> index)
        {
            _roots.Add(parent);
            Copy(parent);

            void Copy(Entity current)
            {
                if (!index.TryGetValue(current, out var children) || Branches.ContainsKey(current)) return;
                Branches.Add(current, [.. children]);
                foreach (var child in children) Copy(child);
            }
        }

        public void Finish()
        {
            var result = Outcome<Exception>.Success;
            foreach (var parent in _roots) result = result.Combine(Resolve(parent));
            result.ThrowIfFailed();
        }

        private Outcome<Exception> Resolve(Entity parent)
        {
            var result = Outcome<Exception>.Success;
            if (!Branches.Remove(parent, out var children)) return result;
            if (parent.IsValid && parent.GetStateUnchecked().Releasing) {
                ((IWorldEntityHost)parent.GetStateUnchecked().Host!).AfterRelease(parent,
                    () => FinishBranch(parent, children, parent.IsValid && parent.Contains<Node<TTag>>()).ThrowIfFailed());
                return result;
            }
            return FinishBranch(parent, children, false);
        }

        private Outcome<Exception> FinishBranch(Entity parent, Entity[] children, bool retained)
        {
            var result = Outcome<Exception>.Success;
            if (retained) result = result.Attempt(() => Restore(world, parent));
            foreach (var child in children) {
                if (!child.IsValid || !child.Contains<Node<TTag>>() || child.Get<Node<TTag>>().Parent != parent) continue;
                if (retained) {
                    if (!child.GetStateUnchecked().Releasing) result = result.Attempt(() => Restore(world, child));
                    continue;
                }
                result = result.Attempt(child.Destroy);
                if (!child.IsValid) result = result.Combine(Resolve(child));
                else if (child.GetStateUnchecked().Releasing) {
                    if (Branches.ContainsKey(child)) result = result.Combine(Resolve(child));
                    else if (!_roots.Contains(child)) RestoreAfterRelease(world, child);
                }
                else if (child.Contains<Node<TTag>>() && child.Get<Node<TTag>>().Parent == parent)
                    result = result.Attempt(() => Restore(world, child));
            }
            return result;
        }
    }

    private static void RestoreAfterRelease(World world, Entity child)
    {
        ((IWorldEntityHost)child.GetStateUnchecked().Host!).AfterRelease(child, () => {
            if (child.IsValid && child.Contains<Node<TTag>>()) Restore(world, child);
        });
    }

    private static void Restore(World world, Entity entity)
    {
        ref var node = ref entity.Get<Node<TTag>>();
        if (node.Parent is { } parent && (!parent.IsValid || !parent.Contains<Node<TTag>>())) node.Parent = null;
        node._attachedParent = null;
        if (world.TryGetAddon<Hierarchy<TTag>>(out var owner)) owner.Attach(entity, ref node, entering: true);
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
                    if (child.IsValid) RestoreAfterRelease(World, child);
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
            if (children.Retiring) {
                _children.Remove(entity);
                children.Clear();
                children.Retiring = false;
                ReturnChildren(children);
            }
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
