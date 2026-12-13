using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

public record struct ComponentInfo(Type Type, IntPtr Offset, int TypeIndex);

public static class EntityDescriptor<TEntity>
    where TEntity : struct, IHList
{
    public static readonly ImmutableArray<ComponentInfo> Components;
    public static readonly FrozenDictionary<Type, IntPtr> Offsets;
    public static readonly ImmutableArray<nint> OffsetSlots;

    private unsafe struct OffsetRecorder(
        List<ComponentInfo> components, Dictionary<Type, IntPtr> offsets, IntPtr entityPtr)
        : IRefGenericHandler<IHList>
    {
        private struct HeadRecorder(
            List<ComponentInfo> components, Dictionary<Type, IntPtr> offsets, IntPtr entityPtr)
            : IRefGenericHandler
        {
            public readonly void Handle<T>(ref T value)
            {
                var compPtr = (IntPtr)Unsafe.AsPointer(ref value);
                var offset = compPtr - entityPtr;
                if (!offsets.TryAdd(typeof(T), offset)) {
                    throw new InvalidDataException("Entity cannot have multiple components of the same type");
                }
                components.Add(new(typeof(T), offset, InternalComponentIndexer<T>.Index));
            }
        }

        private HeadRecorder _headRecorder = new(components, offsets, entityPtr);

        public void Handle<T>(ref T value) where T : IHList
        {
            value.HandleHeadRef(ref _headRecorder);
            value.HandleTailRef(ref this);
        }
    }

    static unsafe EntityDescriptor()
    {
        if (typeof(TEntity) == typeof(EmptyHList)) {
            Components = [];
            Offsets = new Dictionary<Type, IntPtr>().ToFrozenDictionary();
            OffsetSlots = [];
            return;
        }

        var components = new List<ComponentInfo>();
        var offsets = new Dictionary<Type, IntPtr>();

        var defaultEntity = default(TEntity);
        var entityPtr = (IntPtr)Unsafe.AsPointer(ref defaultEntity);

        new OffsetRecorder(components, offsets, entityPtr).Handle(ref defaultEntity);
        Offsets = offsets.ToFrozenDictionary();
        Components = [..components];

        var slots = new nint[Components.Select(info => info.TypeIndex).Max() + 1];
        Array.Fill(slots, -1);
        foreach (var info in Components) {
            slots[info.TypeIndex] = info.Offset;
        }
        OffsetSlots = ImmutableCollectionsMarshal.AsImmutableArray(slots);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ComponentOffset<TComponent> GetOffset<TComponent>()
    {
        var offset = EntityIndexer<TEntity, TComponent>.Offset;
        if (offset < 0) EntityExceptionHelper.ThrowComponentNotFound<TComponent>();
        return new(offset);
    }
}

public readonly struct EntityIndexer<TEntity, TComponent>
    where TEntity : struct, IHList
{
    public static readonly IntPtr Offset =
        EntityDescriptor<TEntity>.Offsets.TryGetValue(typeof(TComponent), out var result)
            ? result : -1;
}

public record EntityDescriptor
{
    private abstract class TypeDispatch
    {
        public abstract void Handle<THandler>(scoped ref THandler handler)
            where THandler : IGenericStructTypeHandler<IHList>, allows ref struct;
    }

    private sealed class TypeDispatch<TEntity> : TypeDispatch where TEntity : struct, IHList
    {
        public static readonly EntityDescriptor s_descriptor = new(
            typeof(TEntity), Unsafe.SizeOf<TEntity>(), EntityDescriptor<TEntity>.Components,
            EntityDescriptor<TEntity>.Offsets, EntityDescriptor<TEntity>.OffsetSlots, new TypeDispatch<TEntity>());

        public override void Handle<THandler>(scoped ref THandler handler) => handler.Handle<TEntity>();
    }

    private readonly TypeDispatch _typeDispatch;

    public void HandleType<THandler>(scoped ref THandler handler)
        where THandler : IGenericStructTypeHandler<IHList>, allows ref struct
        => _typeDispatch.Handle(ref handler);

    public static EntityDescriptor Get<TEntity>()
        where TEntity : struct, IHList
        => TypeDispatch<TEntity>.s_descriptor;

    public Type Type { get; }
    public int MemorySize { get; }

    public ImmutableArray<ComponentInfo> Components { get; }
    public FrozenDictionary<Type, nint> Offsets { get; }
    public ImmutableArray<nint> OffsetSlots { get; }

    private EntityDescriptor(
        Type type, int memorySize, ImmutableArray<ComponentInfo> components,
        FrozenDictionary<Type, nint> offsets, ImmutableArray<nint> offsetSlots, TypeDispatch typeDispatch)
    {
        _typeDispatch = typeDispatch;
        Type = type;
        MemorySize = memorySize;
        Components = components;
        Offsets = offsets;
        OffsetSlots = offsetSlots;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ComponentOffset<TComponent> GetOffset<TComponent>()
    {
        if (!TryGetOffset<TComponent>(out var offset)) EntityExceptionHelper.ThrowComponentNotFound<TComponent>();
        return offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ComponentOffset<TComponent> GetOffsetUnchecked<TComponent>()
        => OffsetSlots[InternalComponentIndexer<TComponent>.Index];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetOffset<TComponent>(out ComponentOffset<TComponent> offset)
        => TryGetOffset(OffsetSlots, out offset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetOffset<TComponent>(ImmutableArray<nint> offsetSlots, out ComponentOffset<TComponent> offset)
    {
        var index = InternalComponentIndexer<TComponent>.Index;
        offset = (uint)index < (uint)offsetSlots.Length ? offsetSlots[index] : -1;
        return offset.Value >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains<TComponent>() => TryGetOffset<TComponent>(out _);
}
