using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Sia.Serialization.Binary;

namespace Sia.Reactors;

public record struct Node<TTag> : IBinaryComponent
{
    public readonly record struct OnIsEnabledChanged(bool Enabled) : IEvent;
    public readonly record struct ChildAdded(Entity Entity) : IEvent;
    public readonly record struct ChildRemoved(Entity Entity) : IEvent;

    public readonly bool IsEnabled => Enabled;

    public bool IsSelfEnabled { get; private set; } = true;

    public Entity? Parent { get; private set; }

    public readonly record struct SetParent(Entity? Value)
        : IReconstructableCommand<SetParent>, IPureCommand<Node<TTag>>, IPropertyCommand<Entity?>
    {
        public static string PropertyName => nameof(Parent);
        public static SetParent ReconstructFromCurrentState(Entity entity) => new(new View(entity).Parent);
        public void Execute(ref Node<TTag> component) => component.Parent = Value;
        public void Execute(World world, Entity target)
        {
            if (Hierarchy<TTag>.Find(world)?.Apply(target, this) != true) Execute(ref target.Get<Node<TTag>>());
        }
        public void Execute(World world, Entity target, ref Node<TTag> component)
        {
            if (Unsafe.AreSame(ref component, ref target.GetOrNullRef<Node<TTag>>())) Execute(world, target);
            else Execute(ref component);
        }
    }

    public readonly record struct SetIsSelfEnabled(bool Value)
        : IReconstructableCommand<SetIsSelfEnabled>, IPureCommand<Node<TTag>>, IPropertyCommand<bool>
    {
        public static string PropertyName => nameof(IsSelfEnabled);
        public static SetIsSelfEnabled ReconstructFromCurrentState(Entity entity) => new(new View(entity).IsSelfEnabled);
        public void Execute(ref Node<TTag> component) => component.IsSelfEnabled = Value;
        public void Execute(World world, Entity target)
        {
            if (Hierarchy<TTag>.Find(world)?.Apply(target, this) != true) Execute(ref target.Get<Node<TTag>>());
        }
        public void Execute(World world, Entity target, ref Node<TTag> component)
        {
            if (Unsafe.AreSame(ref component, ref target.GetOrNullRef<Node<TTag>>())) Execute(world, target);
            else Execute(ref component);
        }
    }

    public readonly ref struct View(Entity entity, World? world = null)
    {
        private readonly World _world = world ?? EntityWorldOwner.Require(entity);
        public World GetWorld() => _world;
        public ref Node<TTag> GetRef() => ref entity.Get<Node<TTag>>();
        public Entity? Parent {
            get => Hierarchy<TTag>.Find(_world) is { } tree ? tree.ParentOf(entity) : GetRef().Parent;
            set => _world.Execute(entity, new SetParent(value));
        }
        public bool IsSelfEnabled {
            get => Hierarchy<TTag>.Find(_world) is { } tree ? tree.IsSelfEnabled(entity) : GetRef().IsSelfEnabled;
            set => _world.Execute(entity, new SetIsSelfEnabled(value));
        }
    }

    public readonly IReadOnlySet<Entity> Children
        => ActiveChildren?.View ?? ImmutableHashSet<Entity>.Empty;

    internal sealed class ChildSet : HashSet<Entity>
    {
        public int Generation { get; private set; }
        private IReadOnlySet<Entity>? _view;
        public IReadOnlySet<Entity> View => _view ??= this.AsReadOnly();

        public bool TryRecycle()
        {
            if (_view != null || Generation == int.MaxValue) return false;
            Generation++;
            return true;
        }
    }

    private int _generation;
    internal bool Enabled = true;
    internal bool PendingCascade;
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

    public Node(Entity? parent, bool isSelfEnabled = true)
    {
        Parent = parent;
        IsSelfEnabled = isSelfEnabled;
    }

    readonly bool IBinaryComponent.Write<TWriter>(
        ref MemoryPackComponentSerializer codec, ref TWriter writer, Entity entity)
    {
        var parent = Parent;
        var enabled = IsSelfEnabled;
        if (entity.Host?.World is { } world && Hierarchy<TTag>.Find(world) is { } tree) {
            parent = tree.ParentOf(entity);
            enabled = tree.IsSelfEnabled(entity);
        }
        return codec.Serialize(ref writer, parent) && codec.Serialize(ref writer, enabled);
    }

    bool IBinaryComponent.Read(ref MemoryPackComponentSerializer codec, ref ReadOnlySequence<byte> buffer,
        Dictionary<EntityId, Entity> entityMap)
    {
        Entity? parent = null;
        var enabled = false;
        if (!codec.Deserialize(ref buffer, ref parent, entityMap) || !codec.Deserialize(ref buffer, ref enabled, entityMap)) return false;
        this = new Node<TTag>(parent, enabled);
        return true;
    }
}
