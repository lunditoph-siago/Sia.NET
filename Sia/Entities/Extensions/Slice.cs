using System.Runtime.CompilerServices;
using static Sia.EntityExtensionsCommon;

namespace Sia;

internal static class Slice<C1>
{
    private ref struct Rows<THandler>(THandler handler) : SliceRange.IRows
        where THandler : ISliceHandler<C1>, allows ref struct
    {
        private THandler _handler = handler;
        private ComponentOffset<C1> _c1;

        public void Bind(EntityDescriptor descriptor)
        {
            _c1 = descriptor.GetOffset<C1>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Handle(ref byte row)
            => _handler.Handle(ref _c1.Get(ref row));
    }

    private readonly ref struct ByRef<THandler>(ref THandler handler) : ISliceHandler<C1>
        where THandler : ISliceHandler<C1>
    {
        private readonly ref THandler _handler = ref handler;

        public void Handle(ref C1 c1) => _handler.Handle(ref c1);
    }

    public static void Visit<THandler>(IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1>
        => SliceRange.VisitAll(query, new Rows<ByRef<THandler>>(new(ref handler)));

    private readonly struct DelegateHandler(
        ComponentHandler<C1> handler) : ISliceHandler<C1>
    {
        public void Handle(ref C1 c1)
            => handler(ref c1);
    }

    public static void Visit(
        IEntityHost host, in ComponentHandler<C1> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DelegateHandler>(new(handler)));

    public static void Record<TResult>(
        IEntityHost host, in RecordData<ComponentRecorder<C1, TResult>, TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1) =>
            data.Value(ref c1, out data.Output.Next())), from, to);

    private readonly ref struct DataHandler<TData>(
        in TData data,
        DataComponentHandler<TData, C1> handler) : ISliceHandler<C1>
    {
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1)
            => handler(_data, ref c1);
    }

    public static void Visit<TData>(
        IEntityHost host, in (TData Data, DataComponentHandler<TData, C1> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DataHandler<TData>>(new(in entry.Data, entry.Handler)));

    public static void Record<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorder<TData, C1, TResult> Recorder), TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1) =>
            data.Value.Recorder(data.Value.UserData, ref c1, out data.Output.Next())), from, to);

    private ref struct EntityHandler(
        ReadOnlySpan<Entity> entities, int from,
        ComponentHandlerWithEntity<C1> handler) : ISliceHandler<C1>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;

        public void Handle(ref C1 c1)
            => handler(_entities[_slot++], ref c1);
    }

    public static void VisitWithEntity(
        IEntityHost host, in ComponentHandlerWithEntity<C1> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityHandler>(new(host.UnsafeGetEntitySpan(), from, handler)));

    public static void RecordWithEntity<TResult>(
        IEntityHost host, in RecordData<ComponentRecorderWithEntity<C1, TResult>, TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1) =>
            data.Value(entity, ref c1, out data.Output.Next())), from, to);

    private ref struct EntityDataHandler<TData>(
        ReadOnlySpan<Entity> entities, int from,
        in TData data,
        DataComponentHandlerWithEntity<TData, C1> handler) : ISliceHandler<C1>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1)
            => handler(_entities[_slot++], _data, ref c1);
    }

    public static void VisitWithEntity<TData>(
        IEntityHost host, in (TData Data, DataComponentHandlerWithEntity<TData, C1> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityDataHandler<TData>>(new(host.UnsafeGetEntitySpan(), from, in entry.Data, entry.Handler)));

    public static void RecordWithEntity<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorderWithEntity<TData, C1, TResult> Recorder), TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1) =>
            data.Value.Recorder(entity, data.Value.UserData, ref c1, out data.Output.Next())), from, to);
}

internal static class Slice<C1, C2>
{
    private ref struct Rows<THandler>(THandler handler) : SliceRange.IRows
        where THandler : ISliceHandler<C1, C2>, allows ref struct
    {
        private THandler _handler = handler;
        private ComponentOffset<C1> _c1;
        private ComponentOffset<C2> _c2;

        public void Bind(EntityDescriptor descriptor)
        {
            _c1 = descriptor.GetOffset<C1>();
            _c2 = descriptor.GetOffset<C2>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Handle(ref byte row)
            => _handler.Handle(ref _c1.Get(ref row), ref _c2.Get(ref row));
    }

    private readonly ref struct ByRef<THandler>(ref THandler handler) : ISliceHandler<C1, C2>
        where THandler : ISliceHandler<C1, C2>
    {
        private readonly ref THandler _handler = ref handler;

        public void Handle(ref C1 c1, ref C2 c2) => _handler.Handle(ref c1, ref c2);
    }

    public static void Visit<THandler>(IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1, C2>
        => SliceRange.VisitAll(query, new Rows<ByRef<THandler>>(new(ref handler)));

    private readonly struct DelegateHandler(
        ComponentHandler<C1, C2> handler) : ISliceHandler<C1, C2>
    {
        public void Handle(ref C1 c1, ref C2 c2)
            => handler(ref c1, ref c2);
    }

    public static void Visit(
        IEntityHost host, in ComponentHandler<C1, C2> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DelegateHandler>(new(handler)));

    public static void Record<TResult>(
        IEntityHost host, in RecordData<ComponentRecorder<C1, C2, TResult>, TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1, ref c2) =>
            data.Value(ref c1, ref c2, out data.Output.Next())), from, to);

    private readonly ref struct DataHandler<TData>(
        in TData data,
        DataComponentHandler<TData, C1, C2> handler) : ISliceHandler<C1, C2>
    {
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1, ref C2 c2)
            => handler(_data, ref c1, ref c2);
    }

    public static void Visit<TData>(
        IEntityHost host, in (TData Data, DataComponentHandler<TData, C1, C2> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DataHandler<TData>>(new(in entry.Data, entry.Handler)));

    public static void Record<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorder<TData, C1, C2, TResult> Recorder), TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1, ref c2) =>
            data.Value.Recorder(data.Value.UserData, ref c1, ref c2, out data.Output.Next())), from, to);

    private ref struct EntityHandler(
        ReadOnlySpan<Entity> entities, int from,
        ComponentHandlerWithEntity<C1, C2> handler) : ISliceHandler<C1, C2>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;

        public void Handle(ref C1 c1, ref C2 c2)
            => handler(_entities[_slot++], ref c1, ref c2);
    }

    public static void VisitWithEntity(
        IEntityHost host, in ComponentHandlerWithEntity<C1, C2> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityHandler>(new(host.UnsafeGetEntitySpan(), from, handler)));

    public static void RecordWithEntity<TResult>(
        IEntityHost host, in RecordData<ComponentRecorderWithEntity<C1, C2, TResult>, TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1, ref c2) =>
            data.Value(entity, ref c1, ref c2, out data.Output.Next())), from, to);

    private ref struct EntityDataHandler<TData>(
        ReadOnlySpan<Entity> entities, int from,
        in TData data,
        DataComponentHandlerWithEntity<TData, C1, C2> handler) : ISliceHandler<C1, C2>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1, ref C2 c2)
            => handler(_entities[_slot++], _data, ref c1, ref c2);
    }

    public static void VisitWithEntity<TData>(
        IEntityHost host, in (TData Data, DataComponentHandlerWithEntity<TData, C1, C2> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityDataHandler<TData>>(new(host.UnsafeGetEntitySpan(), from, in entry.Data, entry.Handler)));

    public static void RecordWithEntity<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorderWithEntity<TData, C1, C2, TResult> Recorder), TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1, ref c2) =>
            data.Value.Recorder(entity, data.Value.UserData, ref c1, ref c2, out data.Output.Next())), from, to);
}

internal static class Slice<C1, C2, C3>
{
    private ref struct Rows<THandler>(THandler handler) : SliceRange.IRows
        where THandler : ISliceHandler<C1, C2, C3>, allows ref struct
    {
        private THandler _handler = handler;
        private ComponentOffset<C1> _c1;
        private ComponentOffset<C2> _c2;
        private ComponentOffset<C3> _c3;

        public void Bind(EntityDescriptor descriptor)
        {
            _c1 = descriptor.GetOffset<C1>();
            _c2 = descriptor.GetOffset<C2>();
            _c3 = descriptor.GetOffset<C3>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Handle(ref byte row)
            => _handler.Handle(ref _c1.Get(ref row), ref _c2.Get(ref row), ref _c3.Get(ref row));
    }

    private readonly ref struct ByRef<THandler>(ref THandler handler) : ISliceHandler<C1, C2, C3>
        where THandler : ISliceHandler<C1, C2, C3>
    {
        private readonly ref THandler _handler = ref handler;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3) => _handler.Handle(ref c1, ref c2, ref c3);
    }

    public static void Visit<THandler>(IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1, C2, C3>
        => SliceRange.VisitAll(query, new Rows<ByRef<THandler>>(new(ref handler)));

    private readonly struct DelegateHandler(
        ComponentHandler<C1, C2, C3> handler) : ISliceHandler<C1, C2, C3>
    {
        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3)
            => handler(ref c1, ref c2, ref c3);
    }

    public static void Visit(
        IEntityHost host, in ComponentHandler<C1, C2, C3> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DelegateHandler>(new(handler)));

    public static void Record<TResult>(
        IEntityHost host, in RecordData<ComponentRecorder<C1, C2, C3, TResult>, TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1, ref c2, ref c3) =>
            data.Value(ref c1, ref c2, ref c3, out data.Output.Next())), from, to);

    private readonly ref struct DataHandler<TData>(
        in TData data,
        DataComponentHandler<TData, C1, C2, C3> handler) : ISliceHandler<C1, C2, C3>
    {
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3)
            => handler(_data, ref c1, ref c2, ref c3);
    }

    public static void Visit<TData>(
        IEntityHost host, in (TData Data, DataComponentHandler<TData, C1, C2, C3> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DataHandler<TData>>(new(in entry.Data, entry.Handler)));

    public static void Record<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorder<TData, C1, C2, C3, TResult> Recorder), TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1, ref c2, ref c3) =>
            data.Value.Recorder(data.Value.UserData, ref c1, ref c2, ref c3, out data.Output.Next())), from, to);

    private ref struct EntityHandler(
        ReadOnlySpan<Entity> entities, int from,
        ComponentHandlerWithEntity<C1, C2, C3> handler) : ISliceHandler<C1, C2, C3>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3)
            => handler(_entities[_slot++], ref c1, ref c2, ref c3);
    }

    public static void VisitWithEntity(
        IEntityHost host, in ComponentHandlerWithEntity<C1, C2, C3> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityHandler>(new(host.UnsafeGetEntitySpan(), from, handler)));

    public static void RecordWithEntity<TResult>(
        IEntityHost host, in RecordData<ComponentRecorderWithEntity<C1, C2, C3, TResult>, TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1, ref c2, ref c3) =>
            data.Value(entity, ref c1, ref c2, ref c3, out data.Output.Next())), from, to);

    private ref struct EntityDataHandler<TData>(
        ReadOnlySpan<Entity> entities, int from,
        in TData data,
        DataComponentHandlerWithEntity<TData, C1, C2, C3> handler) : ISliceHandler<C1, C2, C3>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3)
            => handler(_entities[_slot++], _data, ref c1, ref c2, ref c3);
    }

    public static void VisitWithEntity<TData>(
        IEntityHost host, in (TData Data, DataComponentHandlerWithEntity<TData, C1, C2, C3> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityDataHandler<TData>>(new(host.UnsafeGetEntitySpan(), from, in entry.Data, entry.Handler)));

    public static void RecordWithEntity<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorderWithEntity<TData, C1, C2, C3, TResult> Recorder), TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1, ref c2, ref c3) =>
            data.Value.Recorder(entity, data.Value.UserData, ref c1, ref c2, ref c3, out data.Output.Next())), from, to);
}

internal static class Slice<C1, C2, C3, C4>
{
    private ref struct Rows<THandler>(THandler handler) : SliceRange.IRows
        where THandler : ISliceHandler<C1, C2, C3, C4>, allows ref struct
    {
        private THandler _handler = handler;
        private ComponentOffset<C1> _c1;
        private ComponentOffset<C2> _c2;
        private ComponentOffset<C3> _c3;
        private ComponentOffset<C4> _c4;

        public void Bind(EntityDescriptor descriptor)
        {
            _c1 = descriptor.GetOffset<C1>();
            _c2 = descriptor.GetOffset<C2>();
            _c3 = descriptor.GetOffset<C3>();
            _c4 = descriptor.GetOffset<C4>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Handle(ref byte row)
            => _handler.Handle(
                ref _c1.Get(ref row),
                ref _c2.Get(ref row),
                ref _c3.Get(ref row),
                ref _c4.Get(ref row));
    }

    private readonly ref struct ByRef<THandler>(ref THandler handler) : ISliceHandler<C1, C2, C3, C4>
        where THandler : ISliceHandler<C1, C2, C3, C4>
    {
        private readonly ref THandler _handler = ref handler;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4) => _handler.Handle(ref c1, ref c2, ref c3, ref c4);
    }

    public static void Visit<THandler>(IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1, C2, C3, C4>
        => SliceRange.VisitAll(query, new Rows<ByRef<THandler>>(new(ref handler)));

    private readonly struct DelegateHandler(
        ComponentHandler<C1, C2, C3, C4> handler) : ISliceHandler<C1, C2, C3, C4>
    {
        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4)
            => handler(ref c1, ref c2, ref c3, ref c4);
    }

    public static void Visit(
        IEntityHost host, in ComponentHandler<C1, C2, C3, C4> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DelegateHandler>(new(handler)));

    public static void Record<TResult>(
        IEntityHost host, in RecordData<ComponentRecorder<C1, C2, C3, C4, TResult>, TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1, ref c2, ref c3, ref c4) =>
            data.Value(ref c1, ref c2, ref c3, ref c4, out data.Output.Next())), from, to);

    private readonly ref struct DataHandler<TData>(
        in TData data,
        DataComponentHandler<TData, C1, C2, C3, C4> handler) : ISliceHandler<C1, C2, C3, C4>
    {
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4)
            => handler(_data, ref c1, ref c2, ref c3, ref c4);
    }

    public static void Visit<TData>(
        IEntityHost host, in (TData Data, DataComponentHandler<TData, C1, C2, C3, C4> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DataHandler<TData>>(new(in entry.Data, entry.Handler)));

    public static void Record<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorder<TData, C1, C2, C3, C4, TResult> Recorder), TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1, ref c2, ref c3, ref c4) =>
            data.Value.Recorder(data.Value.UserData, ref c1, ref c2, ref c3, ref c4, out data.Output.Next())), from, to);

    private ref struct EntityHandler(
        ReadOnlySpan<Entity> entities, int from,
        ComponentHandlerWithEntity<C1, C2, C3, C4> handler) : ISliceHandler<C1, C2, C3, C4>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4)
            => handler(_entities[_slot++], ref c1, ref c2, ref c3, ref c4);
    }

    public static void VisitWithEntity(
        IEntityHost host, in ComponentHandlerWithEntity<C1, C2, C3, C4> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityHandler>(new(host.UnsafeGetEntitySpan(), from, handler)));

    public static void RecordWithEntity<TResult>(
        IEntityHost host, in RecordData<ComponentRecorderWithEntity<C1, C2, C3, C4, TResult>, TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1, ref c2, ref c3, ref c4) =>
            data.Value(entity, ref c1, ref c2, ref c3, ref c4, out data.Output.Next())), from, to);

    private ref struct EntityDataHandler<TData>(
        ReadOnlySpan<Entity> entities, int from,
        in TData data,
        DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler) : ISliceHandler<C1, C2, C3, C4>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4)
            => handler(_entities[_slot++], _data, ref c1, ref c2, ref c3, ref c4);
    }

    public static void VisitWithEntity<TData>(
        IEntityHost host, in (TData Data, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityDataHandler<TData>>(new(host.UnsafeGetEntitySpan(), from, in entry.Data, entry.Handler)));

    public static void RecordWithEntity<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, TResult> Recorder), TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1, ref c2, ref c3, ref c4) =>
            data.Value.Recorder(entity, data.Value.UserData, ref c1, ref c2, ref c3, ref c4, out data.Output.Next())), from, to);
}

internal static class Slice<C1, C2, C3, C4, C5>
{
    private ref struct Rows<THandler>(THandler handler) : SliceRange.IRows
        where THandler : ISliceHandler<C1, C2, C3, C4, C5>, allows ref struct
    {
        private THandler _handler = handler;
        private ComponentOffset<C1> _c1;
        private ComponentOffset<C2> _c2;
        private ComponentOffset<C3> _c3;
        private ComponentOffset<C4> _c4;
        private ComponentOffset<C5> _c5;

        public void Bind(EntityDescriptor descriptor)
        {
            _c1 = descriptor.GetOffset<C1>();
            _c2 = descriptor.GetOffset<C2>();
            _c3 = descriptor.GetOffset<C3>();
            _c4 = descriptor.GetOffset<C4>();
            _c5 = descriptor.GetOffset<C5>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Handle(ref byte row)
            => _handler.Handle(
                ref _c1.Get(ref row),
                ref _c2.Get(ref row),
                ref _c3.Get(ref row),
                ref _c4.Get(ref row),
                ref _c5.Get(ref row));
    }

    private readonly ref struct ByRef<THandler>(ref THandler handler) : ISliceHandler<C1, C2, C3, C4, C5>
        where THandler : ISliceHandler<C1, C2, C3, C4, C5>
    {
        private readonly ref THandler _handler = ref handler;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5) => _handler.Handle(ref c1, ref c2, ref c3, ref c4, ref c5);
    }

    public static void Visit<THandler>(IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1, C2, C3, C4, C5>
        => SliceRange.VisitAll(query, new Rows<ByRef<THandler>>(new(ref handler)));

    private readonly struct DelegateHandler(
        ComponentHandler<C1, C2, C3, C4, C5> handler) : ISliceHandler<C1, C2, C3, C4, C5>
    {
        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5)
            => handler(ref c1, ref c2, ref c3, ref c4, ref c5);
    }

    public static void Visit(
        IEntityHost host, in ComponentHandler<C1, C2, C3, C4, C5> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DelegateHandler>(new(handler)));

    public static void Record<TResult>(
        IEntityHost host, in RecordData<ComponentRecorder<C1, C2, C3, C4, C5, TResult>, TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1, ref c2, ref c3, ref c4, ref c5) =>
            data.Value(ref c1, ref c2, ref c3, ref c4, ref c5, out data.Output.Next())), from, to);

    private readonly ref struct DataHandler<TData>(
        in TData data,
        DataComponentHandler<TData, C1, C2, C3, C4, C5> handler) : ISliceHandler<C1, C2, C3, C4, C5>
    {
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5)
            => handler(_data, ref c1, ref c2, ref c3, ref c4, ref c5);
    }

    public static void Visit<TData>(
        IEntityHost host, in (TData Data, DataComponentHandler<TData, C1, C2, C3, C4, C5> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DataHandler<TData>>(new(in entry.Data, entry.Handler)));

    public static void Record<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, TResult> Recorder), TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1, ref c2, ref c3, ref c4, ref c5) =>
            data.Value.Recorder(data.Value.UserData, ref c1, ref c2, ref c3, ref c4, ref c5, out data.Output.Next())), from, to);

    private ref struct EntityHandler(
        ReadOnlySpan<Entity> entities, int from,
        ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler) : ISliceHandler<C1, C2, C3, C4, C5>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5)
            => handler(_entities[_slot++], ref c1, ref c2, ref c3, ref c4, ref c5);
    }

    public static void VisitWithEntity(
        IEntityHost host, in ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityHandler>(new(host.UnsafeGetEntitySpan(), from, handler)));

    public static void RecordWithEntity<TResult>(
        IEntityHost host, in RecordData<ComponentRecorderWithEntity<C1, C2, C3, C4, C5, TResult>, TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1, ref c2, ref c3, ref c4, ref c5) =>
            data.Value(entity, ref c1, ref c2, ref c3, ref c4, ref c5, out data.Output.Next())), from, to);

    private ref struct EntityDataHandler<TData>(
        ReadOnlySpan<Entity> entities, int from,
        in TData data,
        DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler) : ISliceHandler<C1, C2, C3, C4, C5>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5)
            => handler(_entities[_slot++], _data, ref c1, ref c2, ref c3, ref c4, ref c5);
    }

    public static void VisitWithEntity<TData>(
        IEntityHost host, in (TData Data, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityDataHandler<TData>>(new(host.UnsafeGetEntitySpan(), from, in entry.Data, entry.Handler)));

    public static void RecordWithEntity<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, TResult> Recorder), TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1, ref c2, ref c3, ref c4, ref c5) =>
            data.Value.Recorder(entity, data.Value.UserData, ref c1, ref c2, ref c3, ref c4, ref c5, out data.Output.Next())), from, to);
}

internal static class Slice<C1, C2, C3, C4, C5, C6>
{
    private ref struct Rows<THandler>(THandler handler) : SliceRange.IRows
        where THandler : ISliceHandler<C1, C2, C3, C4, C5, C6>, allows ref struct
    {
        private THandler _handler = handler;
        private ComponentOffset<C1> _c1;
        private ComponentOffset<C2> _c2;
        private ComponentOffset<C3> _c3;
        private ComponentOffset<C4> _c4;
        private ComponentOffset<C5> _c5;
        private ComponentOffset<C6> _c6;

        public void Bind(EntityDescriptor descriptor)
        {
            _c1 = descriptor.GetOffset<C1>();
            _c2 = descriptor.GetOffset<C2>();
            _c3 = descriptor.GetOffset<C3>();
            _c4 = descriptor.GetOffset<C4>();
            _c5 = descriptor.GetOffset<C5>();
            _c6 = descriptor.GetOffset<C6>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Handle(ref byte row)
            => _handler.Handle(
                ref _c1.Get(ref row),
                ref _c2.Get(ref row),
                ref _c3.Get(ref row),
                ref _c4.Get(ref row),
                ref _c5.Get(ref row),
                ref _c6.Get(ref row));
    }

    private readonly ref struct ByRef<THandler>(ref THandler handler) : ISliceHandler<C1, C2, C3, C4, C5, C6>
        where THandler : ISliceHandler<C1, C2, C3, C4, C5, C6>
    {
        private readonly ref THandler _handler = ref handler;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5, ref C6 c6) => _handler.Handle(ref c1, ref c2, ref c3, ref c4, ref c5, ref c6);
    }

    public static void Visit<THandler>(IEntityQuery query, ref THandler handler)
        where THandler : ISliceHandler<C1, C2, C3, C4, C5, C6>
        => SliceRange.VisitAll(query, new Rows<ByRef<THandler>>(new(ref handler)));

    private readonly struct DelegateHandler(
        ComponentHandler<C1, C2, C3, C4, C5, C6> handler) : ISliceHandler<C1, C2, C3, C4, C5, C6>
    {
        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5, ref C6 c6)
            => handler(ref c1, ref c2, ref c3, ref c4, ref c5, ref c6);
    }

    public static void Visit(
        IEntityHost host, in ComponentHandler<C1, C2, C3, C4, C5, C6> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DelegateHandler>(new(handler)));

    public static void Record<TResult>(
        IEntityHost host, in RecordData<ComponentRecorder<C1, C2, C3, C4, C5, C6, TResult>, TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6) =>
            data.Value(ref c1, ref c2, ref c3, ref c4, ref c5, ref c6, out data.Output.Next())), from, to);

    private readonly ref struct DataHandler<TData>(
        in TData data,
        DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler) : ISliceHandler<C1, C2, C3, C4, C5, C6>
    {
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5, ref C6 c6)
            => handler(_data, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6);
    }

    public static void Visit<TData>(
        IEntityHost host, in (TData Data, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<DataHandler<TData>>(new(in entry.Data, entry.Handler)));

    public static void Record<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorder<TData, C1, C2, C3, C4, C5, C6, TResult> Recorder), TResult> entry,
        int from, int to)
        => Visit(host, (entry, static (in data, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6) =>
            data.Value.Recorder(data.Value.UserData, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6, out data.Output.Next())), from, to);

    private ref struct EntityHandler(
        ReadOnlySpan<Entity> entities, int from,
        ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler) : ISliceHandler<C1, C2, C3, C4, C5, C6>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5, ref C6 c6)
            => handler(_entities[_slot++], ref c1, ref c2, ref c3, ref c4, ref c5, ref c6);
    }

    public static void VisitWithEntity(
        IEntityHost host, in ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityHandler>(new(host.UnsafeGetEntitySpan(), from, handler)));

    public static void RecordWithEntity<TResult>(
        IEntityHost host, in RecordData<ComponentRecorderWithEntity<C1, C2, C3, C4, C5, C6, TResult>, TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6) =>
            data.Value(entity, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6, out data.Output.Next())), from, to);

    private ref struct EntityDataHandler<TData>(
        ReadOnlySpan<Entity> entities, int from,
        in TData data,
        DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler) : ISliceHandler<C1, C2, C3, C4, C5, C6>
    {
        private readonly ReadOnlySpan<Entity> _entities = entities;
        private int _slot = from;
        private readonly ref readonly TData _data = ref data;

        public void Handle(ref C1 c1, ref C2 c2, ref C3 c3, ref C4 c4, ref C5 c5, ref C6 c6)
            => handler(_entities[_slot++], _data, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6);
    }

    public static void VisitWithEntity<TData>(
        IEntityHost host, in (TData Data, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> Handler) entry, int from, int to)
        => new SliceRange(host, from, to).Visit(new Rows<EntityDataHandler<TData>>(new(host.UnsafeGetEntitySpan(), from, in entry.Data, entry.Handler)));

    public static void RecordWithEntity<TData, TResult>(
        IEntityHost host, in RecordData<(TData UserData, DataComponentRecorderWithEntity<TData, C1, C2, C3, C4, C5, C6, TResult> Recorder), TResult> entry,
        int from, int to)
        => VisitWithEntity(host, (entry, static (entity, in data, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6) =>
            data.Value.Recorder(entity, data.Value.UserData, ref c1, ref c2, ref c3, ref c4, ref c5, ref c6, out data.Output.Next())), from, to);
}
