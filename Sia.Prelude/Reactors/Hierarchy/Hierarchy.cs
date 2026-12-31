using System.Runtime.CompilerServices;

namespace Sia.Reactors;

public class Hierarchy<TTag> : ReactorBase<TypeUnion<Node<TTag>>>
{
    public IReadOnlySet<Entity> Root => _root;

    private readonly HashSet<Entity> _root = [];
    private readonly Stack<HashSet<Entity>> _childrenPool = new();

    public override void OnInitialize(World world)
    {
        base.OnInitialize(world);

        Listen((Entity entity, in Node<TTag>.SetParent cmd) => {
            ref var node = ref entity.Get<Node<TTag>>();

            var parent = node.Parent;
            var previousParent = node._prevParent;

            if (previousParent is { } previous) {
                RemoveFromParent(entity, previous);

                if (parent == null) {
                    _root.Add(entity);
                }
                else if (parent is { } current) {
                    parent = AddToParent(entity, current);
                }
            }
            else if (parent is { } current) {
                _root.Remove(entity);
                parent = AddToParent(entity, current);
            }

            SetIsEnabledRecursively(entity, ref node,
                parent is not { } attached || attached.Get<Node<TTag>>().IsEnabled);
            return false;
        });

        Listen((Entity entity, in Node<TTag>.SetIsSelfEnabled cmd) => {
            ref var node = ref entity.Get<Node<TTag>>();
            SetIsEnabledRecursively(entity, ref node,
                node.Parent is not { } parent || parent.Get<Node<TTag>>().IsEnabled);
        });
    }

    private void SetIsEnabledRecursively(Entity entity, ref Node<TTag> node, bool parentEnabled)
    {
        var prevEnabled = node._enabled;
        var enabled = parentEnabled && node.IsSelfEnabled;
        node._enabled = enabled;

        if (prevEnabled == enabled) {
            return;
        }
        World.Send(entity, new Node<TTag>.OnIsEnabledChanged(enabled));

        if (node._children != null) {
            foreach (var child in node._children) {
                ref var childNode = ref child.Get<Node<TTag>>();
                SetIsEnabledRecursively(child, ref childNode, enabled);
            }
        }
    }

    protected override QuerySubscription Subscribe(IReactiveEntityQuery query)
        => QuerySubscription.Index(query, new Nodes(this), customOnly: true);

    private readonly struct Nodes(Hierarchy<TTag> owner) : IEntityIndex
    {
        public IndexChange Add(Entity entity, IReactiveEntityHost? source)
        {
            owner.OnEntityAdded(entity);
            return default;
        }

        public IndexChange Remove(Entity entity, IReactiveEntityHost? destination, bool defer)
        {
            var node = entity.Get<Node<TTag>>();
            if (defer) return owner.DeferRemoval(entity, node);
            owner.OnEntityRemoved(entity, node, false);
            return default;
        }
    }

    private IndexChange DeferRemoval(Entity entity, Node<TTag> node)
        => new(entity, null, (removed, _) => {
            OnEntityRemoved(removed, node, true);
            return false;
        });

    public override void OnUninitialize(World world)
    {
        EnsureRegistration(world);
        _root.Clear();
        base.OnUninitialize(world);
    }

    private void OnEntityAdded(Entity entity)
    {
        ref var node = ref entity.Get<Node<TTag>>();
        var parent = node.Parent;
        if (parent is { } attached) {
            AddToParent(entity, attached);
        }
        else {
            _root.Add(entity);
        }
    }

    private void OnEntityRemoved(Entity entity, Node<TTag> node, bool committed)
    {
        var result = Outcome<Exception>.Success;
        if (node.Parent is { } parent) {
            result = result.Attempt((owner: this, entity, parent),
                static (in item) => item.owner.RemoveFromParent(item.entity, item.parent));
        }
        else {
            _root.Remove(entity);
        }

        if ((committed ? node : entity.Get<Node<TTag>>())._children is { } children) {
            foreach (var child in children) {
                try {
                    child.Destroy();
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                    if (child.IsValid && child.Contains<Node<TTag>>() && child.Get<Node<TTag>>().Parent == entity) {
                        child.Get<Node<TTag>>().Parent = null;
                        _root.Add(child);
                    }
                }
            }
            ref var current = ref (committed ? ref node._children : ref entity.Get<Node<TTag>>()._children);
            if (current == children) {
                current = null;
                children.Clear();
                _childrenPool.Push(children);
            }
        }
        result.ThrowIfFailed();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity? AddToParent(Entity entity, Entity parent)
    {
        if (!parent.IsValid || parent.GetStateUnchecked().IsLeaving || !parent.Contains<Node<TTag>>()) {
            entity.Get<Node<TTag>>().Parent = null;
            _root.Add(entity);
            return null;
        }
        ref var parentNode = ref parent.Get<Node<TTag>>();
        ref var children = ref parentNode._children;

        children ??= _childrenPool.TryPop(out var pooled) ? pooled : [];
        if (children.Add(entity)) World.Send(parent, new Node<TTag>.ChildAdded(entity));
        return parent;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveFromParent(Entity entity, in Entity parent)
    {
        if (!parent.IsValid || !parent.Contains<Node<TTag>>()) return;
        ref var parentNode = ref parent.Get<Node<TTag>>();
        ref var children = ref parentNode._children;

        if (children is null || !children.Remove(entity)) return;
        if (children.Count == 0 && !parent.GetStateUnchecked().IsLeaving) {
            _childrenPool.Push(children);
            children = null;
        }

        World.Send(parent, new Node<TTag>.ChildRemoved(entity));
    }
}
