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
            if (entity.GetStateUnchecked().Releasing) node.Parent = node.AttachedParent;
            else Attach(entity, ref node);
        });

        Listen((Entity entity, in Node<TTag>.SetIsSelfEnabled cmd) => UpdateEnabled(entity));
        return QuerySubscription.Index(query, new Nodes(this));
    }

    private void UpdateEnabled(Entity entity)
    {
        ref var node = ref entity.Get<Node<TTag>>();
        var enabled = node.IsSelfEnabled && (node.AttachedParent is not { } parent || parent.Get<Node<TTag>>().IsEnabled);
        if (node.IsEnabled == enabled) return;

        var changes = _changes ??= [];
        var start = changes.Count;
        var result = Outcome<Exception>.Success;
        try {
            Apply(entity, ref node, enabled);
            for (var i = 0; i < changes.Count; i++) {
                var (target, value) = changes[i];
                if (!target.IsValid || !target.Contains<Node<TTag>>() || target.Get<Node<TTag>>().IsEnabled != value) {
                    changes[i] = default;
                    continue;
                }
                if (i < start) continue;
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
            currentNode.Enabled = value;
            changes.Add((current, value));
            if (currentNode.ActiveChildren is not { } children) return;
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
            if (node.ChildIndex != null && !owner._children.ContainsKey(entity)) node.ChildIndex = null;
            if (node.Parent is not { } parent) {
                node.AttachedParent = null;
                owner._root.Add(entity);
                if (node.IsEnabled != node.IsSelfEnabled) owner.UpdateEnabled(entity);
            }
            else if (node.AttachedParent == parent && parent.IsValid && parent.GetStateUnchecked().Releasing) return default;
            else owner.Attach(entity, ref node, entering: true);
            return default;
        }

        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
        {
            ref var node = ref entity.Get<Node<TTag>>();
            var parent = node.AttachedParent.GetValueOrDefault();
            if (defer) return new(parent, null, owner._commitRemoval ??= owner.CommitRemoval);
            if (node.ChildIndex != null) owner.CommitRemoval(entity, parent);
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
                    if (child.IsValid && child.Contains<Node<TTag>>()) child.Get<Node<TTag>>().AttachedParent = null;
                }
            }
            children.Clear();
            children.Retiring = false;
            if (parent.IsValid && parent.Contains<Node<TTag>>()) parent.Get<Node<TTag>>().ChildIndex = null;
        }
        _children.Clear();
        if (pending == null) {
            base.OnUninitialize(world);
            return;
        }
        Outcome<Exception>.Success
            .Attempt(() => base.OnUninitialize(world))
            .Attempt(pending.Finish)
            .ThrowIfFailed();
    }

    private sealed class DetachedCascade(World world)
    {
        private readonly List<Entity> _roots = [];
        public readonly Dictionary<Entity, Entity[]> Branches = [];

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
            foreach (var parent in _roots) result = Resolve(parent, result);
            result.ThrowIfFailed();
        }

        private Outcome<Exception> Resolve(Entity parent, Outcome<Exception> result)
        {
            if (!Branches.Remove(parent, out var children)) return result;
            if (!parent.IsValid || !parent.GetStateUnchecked().Releasing) {
                return FinishBranch(parent, children, retained: false, result);
            }

            ((IWorldEntityHost)parent.Host).AfterRelease(parent, () => {
                var retained = parent.IsValid && parent.Contains<Node<TTag>>();
                FinishBranch(parent, children, retained, Outcome<Exception>.Success).ThrowIfFailed();
            });
            return result;
        }

        private Outcome<Exception> FinishBranch(Entity parent, Entity[] children, bool retained, Outcome<Exception> result)
        {
            if (retained) result = result.Attempt((world, parent), static (in item) => Restore(item.world, item.parent));
            foreach (var child in children) {
                if (!IsChildOf(child, parent)) continue;
                if (!retained) result = result.Attempt(child, static (in entity) => entity.Destroy());

                if (!child.IsValid) {
                    result = Resolve(child, result);
                }
                else if (child.GetStateUnchecked().Releasing) {
                    if (Branches.ContainsKey(child)) result = Resolve(child, result);
                    else if (!_roots.Contains(child)) RestoreAfterRelease(world, child);
                }
                else if (retained || IsChildOf(child, parent)) {
                    result = result.Attempt((world, child), static (in item) => Restore(item.world, item.child));
                }
            }
            return result;
        }
    }

    private static bool IsChildOf(Entity child, Entity parent)
        => child.IsValid && child.Contains<Node<TTag>>() && child.Get<Node<TTag>>().Parent == parent;

    private static void RestoreAfterRelease(World world, Entity child)
    {
        ((IWorldEntityHost)child.Host).AfterRelease(child, () => {
            if (child.IsValid && child.Contains<Node<TTag>>()) Restore(world, child);
        });
    }

    private static void Restore(World world, Entity entity)
    {
        ref var node = ref entity.Get<Node<TTag>>();
        if (node.Parent is { } parent && (!parent.IsValid || !parent.Contains<Node<TTag>>())) node.Parent = null;
        node.AttachedParent = null;
        if (world.TryGetAddon<Hierarchy<TTag>>(out var owner)) owner.Attach(entity, ref node, entering: true);
    }

    private void Attach(Entity entity, ref Node<TTag> node, bool entering = false)
    {
        var previous = entering ? null : node.AttachedParent;
        ref var parentNode = ref Unsafe.NullRef<Node<TTag>>();
        if (node.Parent is { } target) parentNode = ref ResolveParent(entity, target, ref node, previous);

        var parent = node.Parent;
        node.AttachedParent = parent;
        var members = _root;
        var added = false;
        if (parent is { } current) {
            if (!entering && previous == null) _root.Remove(entity);
            if (!_children.TryGetValue(current, out var children)) {
                children = _childrenPool.TryPop(out var pooled) ? pooled : [];
                _children.Add(current, children);
            }
            if (children.Count == 0) parentNode.ChildIndex = children;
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

    private ref Node<TTag> ResolveParent(Entity entity, Entity target, scoped ref Node<TTag> node, Entity? previous)
    {
        var host = target.Host;
        var foreign = host != null && host.World != World;
        if (!foreign) {
            ref var parent = ref Unsafe.NullRef<Node<TTag>>();
            if (host != null && !target.GetStateUnchecked().IsLeaving
                && !(host is IReactiveEntityHost reactive && World.IsClosingHost(reactive))) {
                parent = ref target.GetOrNullRef<Node<TTag>>();
            }
            if (Unsafe.IsNullRef(ref parent)) {
                node.Parent = null;
                return ref parent;
            }
            if (target != entity && (node.ChildIndex is not { Count: > 0 } || !IsDescendant(target, entity))) return ref parent;
        }

        node.Parent = node.AttachedParent = previous;
        if (previous == null) _root.Add(entity);
        throw new ArgumentException(foreign ? "The entity belongs to a different world."
            : "The parent would create a cycle.", nameof(target));
    }

    private bool IsDescendant(Entity current, Entity ancestor)
    {
        while (current.Get<Node<TTag>>().AttachedParent is { } parent &&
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
                if (!IsChildOf(child, entity)) continue;
                try {
                    child.Destroy();
                    if (child.IsValid) RestoreAfterRelease(World, child);
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                    if (IsChildOf(child, entity)) {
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
                if (children.TryRecycle()) _childrenPool.Push(children);
            }
        }
        result.ThrowIfFailed();
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveFromParent(Entity entity, Entity parent)
    {
        if (!_children.TryGetValue(parent, out var children) || !children.Remove(entity)) return;
        if (children.Retiring) {
            if (!parent.IsValid || !parent.Contains<Node<TTag>>()) return;
        }
        else if (children.Count == 0 && !children.TryRecycle()) {
            _children.Remove(parent);
            parent.Get<Node<TTag>>().ChildIndex = null;
        }
        if (!World.IsDisposed) World.Send(parent, new Node<TTag>.ChildRemoved(entity));
    }
}
