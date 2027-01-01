using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia.Reactors;

public class Hierarchy<TTag> : ReactorBase<TypeUnion<Node<TTag>>>
{
    private struct Relation
    {
        public Entity? Parent;
        public Node<TTag>.ChildSet? Children;
        public bool SelfEnabled;
        public bool Enabled;
        public bool AdditionPending;
        public long EdgeVersion;
        public long EnabledVersion;
    }

    private readonly Dictionary<Entity, Relation> _nodes = [];
    private readonly Stack<Node<TTag>.ChildSet> _childrenPool = new();
    private HashSet<Entity>? _root;
    private IReadOnlySet<Entity>? _rootView;
    private List<(Entity Entity, long Version)>? _changes;
    private Queue<Branch>? _cascade;
    private readonly record struct Branch(Entity Parent, Node<TTag>.ChildSet Children,
        IReactiveEntityHost? ClosingHost, Node<TTag>.ChildSet? Pending);
    private Func<Entity, Entity, IndexChange>? _commitRemoval;
    private Action<Entity, Entity>? _added;
    private Action<Entity, Entity>? _removed;
    private Action<Entity, Entity>? _drain;
    private long _version;

    public IReadOnlySet<Entity> Root {
        get {
            if (Query is null) return ImmutableHashSet<Entity>.Empty;
            if (_rootView != null) return _rootView;

            _root = [];
            foreach (var (entity, node) in _nodes) {
                if (node.EdgeVersion != 0 && node.Parent == null) _root.Add(entity);
            }
            return _rootView = _root.AsReadOnly();
        }
    }

    public Entity? ParentOf(Entity child) => Get(child).Parent;

    public IReadOnlySet<Entity> Children(Entity parent)
        => Get(parent).Children?.View ?? ImmutableHashSet<Entity>.Empty;

    public bool IsEnabled(Entity entity) => Get(entity).Enabled;

    public bool IsSelfEnabled(Entity entity) => Get(entity).SelfEnabled;

    private ref readonly Relation Get(Entity entity)
    {
        var world = EntityWorldOwner.Require(entity);
        if (!IsAttachedTo(world)) ThrowNotRegistered();
        if (!world.IsOwnerThread) World.ThrowNotOwner();
        ref var record = ref CollectionsMarshal.GetValueRefOrNullRef(_nodes, entity);
        if (Unsafe.IsNullRef(ref record)) {
            throw new InvalidOperationException("The entity has no node in this hierarchy.");
        }
        return ref record;
    }

    public void Reparent(Entity child, Entity? parent)
    {
        if (Query is null) throw new InvalidOperationException("The hierarchy is not attached.");
        EntityWorldOwner.Require(child);
        World.Execute(child, new Node<TTag>.SetParent(parent));
    }

    public void SetSelfEnabled(Entity entity, bool enabled)
    {
        if (Query is null) throw new InvalidOperationException("The hierarchy is not attached.");
        EntityWorldOwner.Require(entity);
        World.Execute(entity, new Node<TTag>.SetIsSelfEnabled(enabled));
    }

    protected override QuerySubscription Subscribe(IReactiveEntityQuery query)
    {
        ref var index = ref World.ComponentIndex<Node<TTag>>();
        if (index != null) throw new InvalidOperationException("The world already has a hierarchy for this tag.");
        index = ReplaceNode;
        return QuerySubscription.Index(query, new Nodes(this));
    }

    public static Hierarchy<TTag>? Find(World world)
        => world.FindComponentIndex<Node<TTag>>()?.Target as Hierarchy<TTag>;

    internal bool Apply(Entity entity, Node<TTag>.SetParent command)
    {
        if (!_nodes.TryGetValue(entity, out var current) || current.EdgeVersion == 0) return false;
        Change(entity, current, command.Value, current.SelfEnabled);
        return true;
    }

    internal bool Apply(Entity entity, Node<TTag>.SetIsSelfEnabled command)
    {
        if (!_nodes.TryGetValue(entity, out var current) || current.EdgeVersion == 0) return false;
        Change(entity, current, current.Parent, command.Value);
        return true;
    }

    private void ReplaceNode(Entity entity, Node<TTag> previous, Node<TTag> current)
    {
        if (_nodes.TryGetValue(entity, out var record) && record.EdgeVersion != 0) {
            Change(entity, record, current.Parent, current.IsSelfEnabled);
        }
    }

    private readonly struct Nodes(Hierarchy<TTag> owner) : IEntityIndex
    {
        public IndexChange Add(Entity entity, IReactiveEntityHost? source, bool defer)
            => owner.Register(entity, defer);

        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
            => defer ? new(default, null, owner._commitRemoval ??= owner.CommitRemoval)
                : owner.CommitRemoval(entity, default);
    }

    private IndexChange Register(Entity entity, bool defer)
    {
        ref var node = ref entity.Get<Node<TTag>>();
        if (node.PendingCascade && node.Parent is { IsValid: true } parent && parent.GetStateUnchecked().Releasing) return default;
        ref var current = ref CollectionsMarshal.GetValueRefOrAddDefault(_nodes, entity, out var exists);
        if (exists && current.EdgeVersion != 0) {
            Project(entity, current);
            return default;
        }
        current.Enabled = node.IsEnabled;
        current.SelfEnabled = node.IsSelfEnabled;
        if (!exists && node.IsEnabled == node.IsSelfEnabled) {
            node.PendingCascade = false;
            node.ChildIndex = null;
            if (node.Parent is not { } target) {
                current.EdgeVersion = ++_version;
                _root?.Add(entity);
                return default;
            }
            ref var ancestor = ref CollectionsMarshal.GetValueRefOrNullRef(_nodes, target);
            if (World.Publishing == null && !Unsafe.IsNullRef(ref ancestor) && ancestor.EdgeVersion != 0 && ancestor.Enabled
                && target.GetStateUnchecked() is { Publication: EntityState.PublicationStatus.Published, IsLeaving: false }
                && target.Host is IReactiveEntityHost host && !World.IsClosingHost(host)) {
                current.Parent = target;
                current.EdgeVersion = ++_version;
                if (Link(entity, target, ref ancestor) && (defer || HasListeners<Node<TTag>.ChildAdded>(target))) {
                    current.AdditionPending = true;
                    return new(target, _added ??= PublishAdded);
                }
                return default;
            }
        }
        return Change(entity, current, node.Parent, node.IsSelfEnabled);
    }

    private void PublishAdded(Entity child, Entity parent)
    {
        ref var live = ref CollectionsMarshal.GetValueRefOrNullRef(_nodes, child);
        if (Unsafe.IsNullRef(ref live) || !live.AdditionPending || live.Parent != parent) return;
        live.AdditionPending = false;
        World.Send(parent, new Node<TTag>.ChildAdded(child));
    }

    private IndexChange PendingChanges(Entity? parent, int start)
        => new(default, (child, _) => NotifyChanges(child, null, parent, start));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasListeners<TEvent>(Entity target) where TEvent : IEvent
        => target.GetStateUnchecked().EventSink != null || !World.Dispatcher.HasNoListeners<TEvent>();

    private static void Project(Entity entity, in Relation record)
    {
        entity.Get<Node<TTag>>() = new Node<TTag>(record.Parent, record.SelfEnabled) {
            IsEnabled = record.Enabled,
            ChildIndex = record.Children
        };
    }

    private IndexChange Change(Entity entity, Relation current, Entity? requested, bool selfEnabled)
    {
        var entering = current.EdgeVersion == 0;
        var previous = current.Parent;
        if (!entering && entity.GetStateUnchecked().Releasing) {
            Project(entity, current);
            return default;
        }

        var parent = requested;
        if (requested is { } proposed && proposed != previous) {
            try {
                parent = ResolveParent(entity, proposed, current.Children != null, entering);
            }
            catch {
                if (entering) {
                    current.EdgeVersion = ++_version;
                    current.Enabled = current.SelfEnabled;
                    _nodes[entity] = current;
                    _root?.Add(entity);
                }
                Project(entity, current);
                throw;
            }
        }

        var changed = entering || previous != parent;
        var added = false;
        var removed = false;
        if (changed) {
            if (parent is { } next) {
                added = Link(entity, next);
                if (!entering && previous == null) _root?.Remove(entity);
            }
            else _root?.Add(entity);
            if (previous is { } prior) removed = Unlink(entity, prior) && !current.AdditionPending;
            current.Parent = parent;
            current.AdditionPending = added;
            current.EdgeVersion = ++_version;
        }

        current.SelfEnabled = selfEnabled;
        var enabled = selfEnabled && (parent is not { } ancestor
            || !_nodes.TryGetValue(ancestor, out var ancestorState) || ancestorState.Enabled);
        var start = _changes?.Count ?? 0;
        if (current.Enabled != enabled) {
            ApplyEnabled(entity, current, enabled);
        }
        else {
            _nodes[entity] = current;
            Project(entity, current);
        }

        if (entering) {
            if (_changes?.Count > start) return PendingChanges(added ? parent : null, start);
            return added ? new(parent!.Value, _added ??= PublishAdded) : default;
        }
        NotifyChanges(entity, removed ? previous : null, added ? parent : null, start);
        return default;
    }

    private void NotifyChanges(Entity entity, Entity? previous, Entity? parent, int start)
    {
        var changes = _changes;
        var result = Outcome<Exception>.Success;
        if (previous is { } old) result = NotifyRemoved(old, entity, result);
        if (parent is { } attached) {
            result = result.Attempt((owner: this, attached, entity), static (in item) =>
                item.owner.PublishAdded(item.entity, item.attached));
        }
        if (changes != null && changes.Count > start) {
            for (var i = start; i < changes.Count; i++) {
                var (target, enabledVersion) = changes[i];
                if (!_nodes.TryGetValue(target, out var state) || state.EnabledVersion != enabledVersion) continue;
                result = result.Attempt((World, target, state.Enabled), static (in item) =>
                    item.World.Send(item.target, new Node<TTag>.OnIsEnabledChanged(item.Enabled)));
            }
            if (changes.Count > start) changes.RemoveRange(start, changes.Count - start);
        }
        result.ThrowIfFailed();
    }

    private Entity? ResolveParent(Entity entity, Entity target, bool hasChildren, bool entering)
    {
        var host = target.Host;
        if (host == null) return null;
        if (host.World != World) throw new ArgumentException("The entity belongs to a different world.", nameof(target));
        var state = target.GetStateUnchecked();
        if ((World.Publishing != null || state.Publication != EntityState.PublicationStatus.Published)
            && !World.IsImportParentAllowed(entity, target, entering)) {
            EntityState.ThrowUnpublished();
        }
        if (state.IsLeaving || !target.Contains<Node<TTag>>()
            || host is IReactiveEntityHost reactive && World.IsClosingHost(reactive)) return null;
        var cursor = target;
        while (true) {
            if (cursor == entity) throw new ArgumentException("The parent would create a cycle.", nameof(target));
            if (!hasChildren || !_nodes.TryGetValue(cursor, out var item) || item.Parent is not { } next) break;
            cursor = next;
        }
        return target;
    }

    private bool Link(Entity child, Entity parent)
    {
        ref var record = ref CollectionsMarshal.GetValueRefOrAddDefault(_nodes, parent, out var exists);
        if (!exists) {
            var node = parent.Get<Node<TTag>>();
            record.Enabled = node.IsEnabled;
            record.SelfEnabled = node.IsSelfEnabled;
        }
        return Link(child, parent, ref record);
    }

    private bool Link(Entity child, Entity parent, ref Relation record)
    {
        var children = record.Children ??= _childrenPool.TryPop(out var pooled) ? pooled : new();
        if (children.Count == 0) parent.Get<Node<TTag>>().ChildIndex = children;
        return children.Add(child);
    }

    private bool Unlink(Entity child, Entity parent)
    {
        ref var record = ref CollectionsMarshal.GetValueRefOrNullRef(_nodes, parent);
        if (Unsafe.IsNullRef(ref record)) {
            if (_cascade != null) {
                foreach (var branch in _cascade) {
                    if (branch.Parent == parent) return branch.Children.Remove(child);
                }
            }
            return false;
        }
        if (record.Children is not { } children || !children.Remove(child)) return false;
        if (children.Count != 0) return true;
        record.Children = null;
        if (record.EdgeVersion == 0) _nodes.Remove(parent);
        if (children.TryRecycle()) _childrenPool.Push(children);
        if (parent.IsValid) {
            ref var node = ref parent.GetOrNullRef<Node<TTag>>();
            if (!Unsafe.IsNullRef(ref node)) node.ChildIndex = null;
        }
        return true;
    }

    private Outcome<Exception> NotifyRemoved(Entity parent, Entity child, Outcome<Exception> result)
    {
        if (!CanNotifyRemoved(parent)) return result;
        return result.Attempt((World, parent, child), static (in item) =>
            item.World.Send(item.parent, new Node<TTag>.ChildRemoved(item.child)));
    }

    private bool CanNotifyRemoved(Entity parent)
        => parent.IsValid && !World.IsDisposed && HasListeners<Node<TTag>.ChildRemoved>(parent)
            && parent.Contains<Node<TTag>>();

    private void ApplyEnabled(Entity entity, Relation record, bool enabled)
    {
        var changes = _changes ??= [];
        var start = changes.Count;
        Set(entity, record, enabled);
        for (var i = start; i < changes.Count; i++) {
            var parent = _nodes[changes[i].Entity];
            if (parent.Children is not { } children) continue;
            foreach (var child in children) {
                var node = _nodes[child];
                var next = parent.Enabled && node.SelfEnabled;
                if (node.Enabled != next) Set(child, node, next);
            }
        }

        void Set(Entity current, Relation state, bool value)
        {
            state.Enabled = value;
            state.EnabledVersion = ++_version;
            _nodes[current] = state;
            Project(current, state);
            changes.Add((current, state.EnabledVersion));
        }
    }

    private IndexChange CommitRemoval(Entity entity, Entity unused)
    {
        if (!_nodes.Remove(entity, out var state)) return default;
        var previous = state.Parent;
        if (previous is { } parent) {
            if (!Unlink(entity, parent) || state.AdditionPending) previous = null;
        }
        else _root?.Remove(entity);

        if (state.Children is not { } children) {
            return previous is { } target && CanNotifyRemoved(target)
                ? new(target, _removed ??= PublishRemoved) : default;
        }

        return QueueCascade(entity, previous, children);
    }

    private IndexChange QueueCascade(Entity entity, Entity? previous, Node<TTag>.ChildSet children)
    {
        var queue = _cascade ??= new();
        var run = queue.Count == 0;
        var closing = entity.Host is IReactiveEntityHost host && World.IsClosingHost(host) ? host : null;
        Node<TTag>.ChildSet? pending = null;
        if (!run && CanNotifyRemoved(entity)) {
            pending = _childrenPool.TryPop(out var pooled) ? pooled : new();
            pending.UnionWith(children);
        }
        var branch = new Branch(entity, children, closing, pending);
        queue.Enqueue(branch);
        if (run) return new(previous ?? default, _drain ??= PublishCascade);
        if (pending != null) return PendingRemoval(branch, previous);
        return previous is { } prior ? new(prior, _removed ??= PublishRemoved) : default;
    }

    private void PublishRemoved(Entity entity, Entity parent)
    {
        if (Query != null && CanNotifyRemoved(parent)) World.Send(parent, new Node<TTag>.ChildRemoved(entity));
    }

    private IndexChange PendingRemoval(Branch branch, Entity? previous)
        => new(default, (entity, _) => {
            var result = Outcome<Exception>.Success;
            if (previous is { } parent) result = NotifyRemoved(parent, entity, result);
            foreach (var child in branch.Pending!) {
                if (branch.Children.Remove(child) && _nodes.TryGetValue(child, out var live) && !live.AdditionPending) {
                    result = NotifyRemoved(entity, child, result);
                }
            }
            result.ThrowIfFailed();
        });

    private void PublishCascade(Entity entity, Entity previous)
    {
        if (_cascade is not { } queue || !queue.TryPeek(out var head) || head.Parent != entity) return;
        var result = Outcome<Exception>.Success;
        if (previous != default) result = NotifyRemoved(previous, entity, result);
        if (_cascade == queue) result = DrainCascade(queue, result);
        result.ThrowIfFailed();
    }

    private Outcome<Exception> DrainCascade(Queue<Branch> queue, Outcome<Exception> result)
    {
        var world = World;
        while (queue.TryPeek(out var branch)) {
            foreach (var child in branch.Pending ?? branch.Children) {
                if (!_nodes.TryGetValue(child, out var record) || record.Parent != branch.Parent) continue;
                if (branch.ClosingHost != null && child.Host == branch.ClosingHost) continue;
                try {
                    child.Destroy();
                    if (child.IsValid && child.GetStateUnchecked().Releasing) RestoreAfterRelease(world, child);
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                    if (_cascade == queue && _nodes.TryGetValue(child, out var live)
                        && live.EdgeVersion == record.EdgeVersion && child.IsValid) {
                        result = result.Attempt((owner: this, child, live), static (in item) =>
                            item.owner.Change(item.child, item.live, null, item.live.SelfEnabled));
                    }
                }
            }
            if (_cascade != queue) break;
            queue.Dequeue();
            branch.Children.Clear();
            if (branch.Children.TryRecycle()) _childrenPool.Push(branch.Children);
            if (branch.Pending != null) {
                branch.Pending.Clear();
                _childrenPool.Push(branch.Pending);
            }
        }
        return result;
    }

    public override void OnUninitialize(World world)
    {
        if (!IsAttachedTo(world)) ThrowNotRegistered();
        if (!world.IsOwnerThread) World.ThrowNotOwner();
        world.ComponentIndex<Node<TTag>>() -= ReplaceNode;
        DetachedCascade? pending = null;
        if (_cascade != null) {
            foreach (var branch in _cascade) {
                (pending ??= new(world)).Capture(branch.Parent, branch.Pending ?? branch.Children, _nodes);
                branch.Children.Clear();
                branch.Pending?.Clear();
            }
            _cascade = null;
        }
        foreach (var (parent, state) in _nodes) {
            if (state.Children != null && parent.IsValid && parent.GetStateUnchecked().Releasing) {
                (pending ??= new(world)).Capture(parent, state.Children, _nodes);
            }
        }

        _changes?.Clear();
        _changes = null;
        _root?.Clear();
        _root = null;
        _rootView = null;
        foreach (var (entity, record) in _nodes) {
            record.Children?.Clear();
            if (!entity.IsValid || !entity.Contains<Node<TTag>>()) continue;
            ref var node = ref entity.Get<Node<TTag>>();
            if (record.EdgeVersion != 0) {
                node = new Node<TTag>(record.Parent, record.SelfEnabled) {
                    IsEnabled = record.Enabled,
                    PendingCascade = record.Parent is { } parent && pending?.Branches.ContainsKey(parent) == true
                };
            }
            else node.ChildIndex = null;
        }
        _nodes.Clear();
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
        private readonly HashSet<Entity> _roots = [];
        private readonly Queue<Entity> _pending = [];
        public readonly Dictionary<Entity, Entity[]> Branches = [];

        public void Capture(Entity parent, Node<TTag>.ChildSet children, Dictionary<Entity, Relation> nodes)
        {
            _roots.Add(parent);
            if (Branches.ContainsKey(parent)) return;
            Branches.Add(parent, [.. children]);
            _pending.Enqueue(parent);
            while (_pending.TryDequeue(out var current)) {
                foreach (var child in Branches[current]) {
                    if (Branches.ContainsKey(child) || !nodes.TryGetValue(child, out var record)
                        || record.Children == null || record.Parent != current) continue;
                    Branches.Add(child, [.. record.Children]);
                    _pending.Enqueue(child);
                }
            }
        }

        public void Finish()
        {
            foreach (var parent in _roots) _pending.Enqueue(parent);
            Drain(Outcome<Exception>.Success);
        }

        private void Drain(Outcome<Exception> result)
        {
            while (_pending.TryDequeue(out var entity)) {
                if (!Branches.Remove(entity, out var children)) continue;
                if (entity.IsValid && entity.GetStateUnchecked().Releasing) {
                    Defer(entity, children);
                }
                else result = FinishBranch(entity, children, retained: false, result);
            }
            result.ThrowIfFailed();
        }

        private void Defer(Entity entity, Entity[] children)
        {
            ((IWorldEntityHost)entity.Host).AfterRelease(entity, () => {
                var retained = entity.IsValid && entity.Contains<Node<TTag>>();
                Drain(FinishBranch(entity, children, retained, Outcome<Exception>.Success));
            });
        }

        private Outcome<Exception> FinishBranch(Entity parent, Entity[] children, bool retained, Outcome<Exception> result)
        {
            if (retained) result = result.Attempt((world, parent), static (in item) => Restore(item.world, item.parent));
            foreach (var child in children) {
                if (!IsChildOf(child, parent)) continue;
                if (!retained) result = result.Attempt(child, static (in entity) => entity.Destroy());
                if (!child.IsValid) {
                    _pending.Enqueue(child);
                }
                else if (child.GetStateUnchecked().Releasing) {
                    if (Branches.ContainsKey(child)) _pending.Enqueue(child);
                    else if (!_roots.Contains(child)) RestoreAfterRelease(world, child);
                }
                else if (retained || IsChildOf(child, parent)) {
                    result = result.Attempt((world, child), static (in item) => Restore(item.world, item.child));
                }
            }
            return result;
        }

        private bool IsChildOf(Entity child, Entity parent)
        {
            if (!child.IsValid || !child.Contains<Node<TTag>>()) return false;
            if (Find(world) is { } tree && tree._nodes.TryGetValue(child, out var live) && live.EdgeVersion != 0) {
                return live.Parent == parent;
            }
            return child.Get<Node<TTag>>().Parent == parent;
        }
    }

    private static void RestoreAfterRelease(World world, Entity child)
    {
        ((IWorldEntityHost)child.Host).AfterRelease(child, () => {
            if (child.IsValid && child.Contains<Node<TTag>>()) Restore(world, child);
        });
    }

    private static void Restore(World world, Entity entity)
    {
        ref var node = ref entity.Get<Node<TTag>>();
        if (Find(world) is { } tree) {
            if (tree._nodes.TryGetValue(entity, out var current) && current.EdgeVersion != 0) {
                if (current.Parent is { } prior && (!prior.IsValid || !prior.Contains<Node<TTag>>())) {
                    tree.Change(entity, current, null, current.SelfEnabled);
                }
                return;
            }
            node.PendingCascade = false;
            tree.Register(entity, defer: false).Publish(entity);
            return;
        }
        node.PendingCascade = false;
        if (node.Parent is { } parent && (!parent.IsValid || !parent.Contains<Node<TTag>>())) {
            node = new Node<TTag>(null, node.IsSelfEnabled) { IsEnabled = node.IsSelfEnabled };
        }
    }
}
