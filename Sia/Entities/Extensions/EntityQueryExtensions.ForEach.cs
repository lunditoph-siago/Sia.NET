using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Sia.EntityExtensionsCommon;

namespace Sia;

public static partial class EntityQueryExtensions
{
    #region ForEach

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner>(
        this IEntityQuery query, EntityHandler handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in EntityHandler handler, int from, int to) => {
                for (var i = from; i != to; ++i) {
                    handler(host.GetEntity(i));
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner, TData>(
        this IEntityQuery query, in TData userData, EntityHandler<TData> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData, EntityHandler<TData>) entry, int from, int to) => {
                ref readonly var data = ref entry.Item1;
                var handler = entry.Item2;
                for (var i = from; i != to; ++i) {
                    handler(data, host.GetEntity(i));
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner>(
        this IEntityQuery query, SimpleEntityHandler handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.ForEach(handler,
            static (in SimpleEntityHandler handler, Entity entity)
                => handler(entity), runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TRunner, TData>(
        this IEntityQuery query, in TData userData, SimpleEntityHandler<TData> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.ForEach((handler, userData),
            static (in (SimpleEntityHandler<TData>, TData) data, Entity entity)
                => data.Item1(data.Item2, entity), runner, barrier);

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach(this IEntityQuery query, EntityHandler handler)
        => query.ForEach(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TData>(
        this IEntityQuery query, in TData data, EntityHandler<TData> handler)
        => query.ForEach(data, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach(this IEntityQuery query, SimpleEntityHandler handler)
        => query.ForEach(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEach<TData>(
        this IEntityQuery query, in TData data, SimpleEntityHandler<TData> handler)
        => query.ForEach(data, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel(this IEntityQuery query, EntityHandler handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForEach(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel<TData>(
        this IEntityQuery query, in TData data, EntityHandler<TData> handler)
        => RunnerBarrier.Run((query, data, handler), static (args, barrier) =>
            args.query.ForEach(args.data, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel(this IEntityQuery query, SimpleEntityHandler handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForEach(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForEachOnParallel<TData>(
        this IEntityQuery query, in TData data, SimpleEntityHandler<TData> handler)
        => RunnerBarrier.Run((query, data, handler), static (args, barrier) =>
            args.query.ForEach(args.data, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner

    #endregion // ForEach

    #region ForSlice

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1>(
        this IEntityQuery query, ComponentHandler<C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandler<C1> action, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
                    if (desc.Type == typeof(HList<C1, EmptyHList>)) {
                        VisitSequential<HList<C1, EmptyHList>>(ref first, from, to, handler);
                    }
                    else {
                        VisitSequential<byte>(ref first, from, to, handler);
                    }
                    GuardSequentialBytes(host, bytes);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitSequential<TRow>(scoped ref byte first, int from, int to, ComponentHandler<C1> handler)
                    {
                        ref var c1 = ref c1Offset.Get(ref first);
                        var stride = typeof(TRow) == typeof(byte) ? (nint)size : Unsafe.SizeOf<TRow>();
                        var end = to * stride;
                        for (var offset = from * stride; offset < end; offset += stride) {
                            handler(ref Unsafe.AddByteOffset(ref c1, offset));
                        }
                    }
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ComponentHandler<C1> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(ref c1Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(ref c1Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2>(
        this IEntityQuery query, ComponentHandler<C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandler<C1, C2> action, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
                    if (desc.Type == typeof(HList<C1, HList<C2, EmptyHList>>)) {
                        VisitSequential<HList<C1, HList<C2, EmptyHList>>>(ref first, from, to, handler);
                    }
                    else {
                        VisitSequential<byte>(ref first, from, to, handler);
                    }
                    GuardSequentialBytes(host, bytes);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitSequential<TRow>(scoped ref byte first, int from, int to, ComponentHandler<C1, C2> handler)
                    {
                        ref var c1 = ref c1Offset.Get(ref first);
                        ref var c2 = ref c2Offset.Get(ref first);
                        var stride = typeof(TRow) == typeof(byte) ? (nint)size : Unsafe.SizeOf<TRow>();
                        var end = to * stride;
                        for (var offset = from * stride; offset < end; offset += stride) {
                            handler(
                                ref Unsafe.AddByteOffset(ref c1, offset),
                                ref Unsafe.AddByteOffset(ref c2, offset));
                        }
                    }
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ComponentHandler<C1, C2> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandler<C1, C2, C3> action, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
                    if (desc.Type == typeof(HList<C1, HList<C2, HList<C3, EmptyHList>>>)) {
                        VisitSequential<HList<C1, HList<C2, HList<C3, EmptyHList>>>>(ref first, from, to, handler);
                    }
                    else {
                        VisitSequential<byte>(ref first, from, to, handler);
                    }
                    GuardSequentialBytes(host, bytes);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitSequential<TRow>(scoped ref byte first, int from, int to, ComponentHandler<C1, C2, C3> handler)
                    {
                        ref var c1 = ref c1Offset.Get(ref first);
                        ref var c2 = ref c2Offset.Get(ref first);
                        ref var c3 = ref c3Offset.Get(ref first);
                        var stride = typeof(TRow) == typeof(byte) ? (nint)size : Unsafe.SizeOf<TRow>();
                        var end = to * stride;
                        for (var offset = from * stride; offset < end; offset += stride) {
                            handler(
                                ref Unsafe.AddByteOffset(ref c1, offset),
                                ref Unsafe.AddByteOffset(ref c2, offset),
                                ref Unsafe.AddByteOffset(ref c3, offset));
                        }
                    }
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ComponentHandler<C1, C2, C3> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandler<C1, C2, C3, C4> action, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
                    if (desc.Type == typeof(HList<C1, HList<C2, HList<C3, HList<C4, EmptyHList>>>>)) {
                        VisitSequential<HList<C1, HList<C2, HList<C3, HList<C4, EmptyHList>>>>>(ref first, from, to, handler);
                    }
                    else {
                        VisitSequential<byte>(ref first, from, to, handler);
                    }
                    GuardSequentialBytes(host, bytes);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitSequential<TRow>(scoped ref byte first, int from, int to, ComponentHandler<C1, C2, C3, C4> handler)
                    {
                        ref var c1 = ref c1Offset.Get(ref first);
                        ref var c2 = ref c2Offset.Get(ref first);
                        ref var c3 = ref c3Offset.Get(ref first);
                        ref var c4 = ref c4Offset.Get(ref first);
                        var stride = typeof(TRow) == typeof(byte) ? (nint)size : Unsafe.SizeOf<TRow>();
                        var end = to * stride;
                        for (var offset = from * stride; offset < end; offset += stride) {
                            handler(
                                ref Unsafe.AddByteOffset(ref c1, offset),
                                ref Unsafe.AddByteOffset(ref c2, offset),
                                ref Unsafe.AddByteOffset(ref c3, offset),
                                ref Unsafe.AddByteOffset(ref c4, offset));
                        }
                    }
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ComponentHandler<C1, C2, C3, C4> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandler<C1, C2, C3, C4, C5> action, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var c5Offset = desc.GetOffset<C5>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
                    if (desc.Type == typeof(HList<C1, HList<C2, HList<C3, HList<C4, HList<C5, EmptyHList>>>>>)) {
                        VisitSequential<HList<C1, HList<C2, HList<C3, HList<C4, HList<C5, EmptyHList>>>>>>(ref first, from, to, handler);
                    }
                    else {
                        VisitSequential<byte>(ref first, from, to, handler);
                    }
                    GuardSequentialBytes(host, bytes);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitSequential<TRow>(scoped ref byte first, int from, int to, ComponentHandler<C1, C2, C3, C4, C5> handler)
                    {
                        ref var c1 = ref c1Offset.Get(ref first);
                        ref var c2 = ref c2Offset.Get(ref first);
                        ref var c3 = ref c3Offset.Get(ref first);
                        ref var c4 = ref c4Offset.Get(ref first);
                        ref var c5 = ref c5Offset.Get(ref first);
                        var stride = typeof(TRow) == typeof(byte) ? (nint)size : Unsafe.SizeOf<TRow>();
                        var end = to * stride;
                        for (var offset = from * stride; offset < end; offset += stride) {
                            handler(
                                ref Unsafe.AddByteOffset(ref c1, offset),
                                ref Unsafe.AddByteOffset(ref c2, offset),
                                ref Unsafe.AddByteOffset(ref c3, offset),
                                ref Unsafe.AddByteOffset(ref c4, offset),
                                ref Unsafe.AddByteOffset(ref c5, offset));
                        }
                    }
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ComponentHandler<C1, C2, C3, C4, C5> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor),
                                    ref c5Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef),
                            ref c5Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandler<C1, C2, C3, C4, C5, C6> action, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var c5Offset = desc.GetOffset<C5>();
                var c6Offset = desc.GetOffset<C6>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
                    if (desc.Type == typeof(HList<C1, HList<C2, HList<C3, HList<C4, HList<C5, HList<C6, EmptyHList>>>>>>)) {
                        VisitSequential<HList<C1, HList<C2, HList<C3, HList<C4, HList<C5, HList<C6, EmptyHList>>>>>>>(ref first, from, to, handler);
                    }
                    else {
                        VisitSequential<byte>(ref first, from, to, handler);
                    }
                    GuardSequentialBytes(host, bytes);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitSequential<TRow>(scoped ref byte first, int from, int to, ComponentHandler<C1, C2, C3, C4, C5, C6> handler)
                    {
                        ref var c1 = ref c1Offset.Get(ref first);
                        ref var c2 = ref c2Offset.Get(ref first);
                        ref var c3 = ref c3Offset.Get(ref first);
                        ref var c4 = ref c4Offset.Get(ref first);
                        ref var c5 = ref c5Offset.Get(ref first);
                        ref var c6 = ref c6Offset.Get(ref first);
                        var stride = typeof(TRow) == typeof(byte) ? (nint)size : Unsafe.SizeOf<TRow>();
                        var end = to * stride;
                        for (var offset = from * stride; offset < end; offset += stride) {
                            handler(
                                ref Unsafe.AddByteOffset(ref c1, offset),
                                ref Unsafe.AddByteOffset(ref c2, offset),
                                ref Unsafe.AddByteOffset(ref c3, offset),
                                ref Unsafe.AddByteOffset(ref c4, offset),
                                ref Unsafe.AddByteOffset(ref c5, offset),
                                ref Unsafe.AddByteOffset(ref c6, offset));
                        }
                    }
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ComponentHandler<C1, C2, C3, C4, C5, C6> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor),
                                    ref c5Offset.Get(ref cursor),
                                    ref c6Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef),
                            ref c5Offset.Get(ref byteRef),
                            ref c6Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandler<TData, C1> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    var stride = (nint)size;
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), from * stride);
                    ref C1 c1 = ref c1Offset.Get(ref cursor);
                    for (var i = from; i < to; i++) {
                        handler(userData, ref c1);
                        c1 = ref Unsafe.AddByteOffset(ref c1, stride);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, in TData userData,
                        DataComponentHandler<TData, C1> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(userData, ref c1Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(userData, ref c1Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandler<TData, C1, C2> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    var stride = (nint)size;
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), from * stride);
                    ref C1 c1 = ref c1Offset.Get(ref cursor);
                    ref C2 c2 = ref c2Offset.Get(ref cursor);
                    for (var i = from; i < to; i++) {
                        handler(userData, ref c1, ref c2);
                        c1 = ref Unsafe.AddByteOffset(ref c1, stride);
                        c2 = ref Unsafe.AddByteOffset(ref c2, stride);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, in TData userData,
                        DataComponentHandler<TData, C1, C2> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(userData,
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(userData,
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandler<TData, C1, C2, C3> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(userData,
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, in TData userData,
                        DataComponentHandler<TData, C1, C2, C3> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(userData,
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(userData,
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandler<TData, C1, C2, C3, C4> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(userData,
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor),
                            ref c4Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, in TData userData,
                        DataComponentHandler<TData, C1, C2, C3, C4> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(userData,
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(userData,
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandler<TData, C1, C2, C3, C4, C5> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var c5Offset = desc.GetOffset<C5>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(userData,
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor),
                            ref c4Offset.Get(ref cursor),
                            ref c5Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, in TData userData,
                        DataComponentHandler<TData, C1, C2, C3, C4, C5> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(userData,
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor),
                                    ref c5Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(userData,
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef),
                            ref c5Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var c5Offset = desc.GetOffset<C5>();
                var c6Offset = desc.GetOffset<C6>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(userData,
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor),
                            ref c4Offset.Get(ref cursor),
                            ref c5Offset.Get(ref cursor),
                            ref c6Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, in TData userData,
                        DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(userData,
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor),
                                    ref c5Offset.Get(ref cursor),
                                    ref c6Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(userData,
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef),
                            ref c5Offset.Get(ref byteRef),
                            ref c6Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1>(
        this IEntityQuery query, ComponentHandler<C1> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2>(
        this IEntityQuery query, ComponentHandler<C1, C2> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5, C6> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1>(
        this IEntityQuery query, ComponentHandler<C1> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2>(
        this IEntityQuery query, ComponentHandler<C1, C2> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandler<C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandler<TData, C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner

    #endregion // ForSlice

    #region ForSlice_WithEntity

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandlerWithEntity<C1> action, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    var stride = (nint)size;
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), from * stride);
                    ref C1 c1 = ref c1Offset.Get(ref cursor);
                    for (var i = from; i < to; i++) {
                        handler(entities[i], ref c1);
                        c1 = ref Unsafe.AddByteOffset(ref c1, stride);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities,
                        ComponentHandlerWithEntity<C1> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i], ref c1Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i], ref c1Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandlerWithEntity<C1, C2> action, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    var stride = (nint)size;
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), from * stride);
                    ref C1 c1 = ref c1Offset.Get(ref cursor);
                    ref C2 c2 = ref c2Offset.Get(ref cursor);
                    for (var i = from; i < to; i++) {
                        handler(entities[i], ref c1, ref c2);
                        c1 = ref Unsafe.AddByteOffset(ref c1, stride);
                        c2 = ref Unsafe.AddByteOffset(ref c2, stride);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities,
                        ComponentHandlerWithEntity<C1, C2> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i],
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i],
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandlerWithEntity<C1, C2, C3> action, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(entities[i],
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities,
                        ComponentHandlerWithEntity<C1, C2, C3> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i],
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i],
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandlerWithEntity<C1, C2, C3, C4> action, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(entities[i],
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor),
                            ref c4Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities,
                        ComponentHandlerWithEntity<C1, C2, C3, C4> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i],
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i],
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandlerWithEntity<C1, C2, C3, C4, C5> action, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var c5Offset = desc.GetOffset<C5>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(entities[i],
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor),
                            ref c4Offset.Get(ref cursor),
                            ref c5Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities,
                        ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i],
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor),
                                    ref c5Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i],
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef),
                            ref c5Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle(handler,
            static (IEntityHost host, in ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> action, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                var handler = action;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var c5Offset = desc.GetOffset<C5>();
                var c6Offset = desc.GetOffset<C6>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(entities[i],
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor),
                            ref c4Offset.Get(ref cursor),
                            ref c5Offset.Get(ref cursor),
                            ref c6Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities,
                        ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i],
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor),
                                    ref c5Offset.Get(ref cursor),
                                    ref c6Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i],
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef),
                            ref c5Offset.Get(ref byteRef),
                            ref c6Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandlerWithEntity<TData, C1> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    var stride = (nint)size;
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), from * stride);
                    ref C1 c1 = ref c1Offset.Get(ref cursor);
                    for (var i = from; i < to; i++) {
                        handler(entities[i], userData, ref c1);
                        c1 = ref Unsafe.AddByteOffset(ref c1, stride);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities, in TData userData,
                        DataComponentHandlerWithEntity<TData, C1> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i], userData, ref c1Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i], userData, ref c1Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandlerWithEntity<TData, C1, C2> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    var stride = (nint)size;
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), from * stride);
                    ref C1 c1 = ref c1Offset.Get(ref cursor);
                    ref C2 c2 = ref c2Offset.Get(ref cursor);
                    for (var i = from; i < to; i++) {
                        handler(entities[i], userData, ref c1, ref c2);
                        c1 = ref Unsafe.AddByteOffset(ref c1, stride);
                        c2 = ref Unsafe.AddByteOffset(ref c2, stride);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities, in TData userData,
                        DataComponentHandlerWithEntity<TData, C1, C2> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i], userData,
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i], userData,
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandlerWithEntity<TData, C1, C2, C3> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(entities[i], userData,
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities, in TData userData,
                        DataComponentHandlerWithEntity<TData, C1, C2, C3> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i], userData,
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i], userData,
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(entities[i], userData,
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor),
                            ref c4Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities, in TData userData,
                        DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i], userData,
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i], userData,
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var c5Offset = desc.GetOffset<C5>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(entities[i], userData,
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor),
                            ref c4Offset.Get(ref cursor),
                            ref c5Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities, in TData userData,
                        DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i], userData,
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor),
                                    ref c5Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i], userData,
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef),
                            ref c5Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TRunner, TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler, TRunner runner, RunnerBarrier? barrier)
        where TRunner : IRunner
        => query.Handle((userData, handler),
            static (IEntityHost host, in (TData UserData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> Handler) entry, int from, int to) => {
                var desc = host.Descriptor;
                var entities = host.UnsafeGetEntitySpan();
                if (from == to) return;

                ref readonly var userData = ref entry.UserData;
                var handler = entry.Handler;
                var c1Offset = desc.GetOffset<C1>();
                var c2Offset = desc.GetOffset<C2>();
                var c3Offset = desc.GetOffset<C3>();
                var c4Offset = desc.GetOffset<C4>();
                var c5Offset = desc.GetOffset<C5>();
                var c6Offset = desc.GetOffset<C6>();
                var size = desc.MemorySize;

                if (host.TryGetSequentialBytes(out var bytes)) {
                    ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
                    for (var i = from; i < to; i++) {
                        handler(entities[i], userData,
                            ref c1Offset.Get(ref cursor),
                            ref c2Offset.Get(ref cursor),
                            ref c3Offset.Get(ref cursor),
                            ref c4Offset.Get(ref cursor),
                            ref c5Offset.Get(ref cursor),
                            ref c6Offset.Get(ref cursor));
                        cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                    }
                    GuardSequentialBytes(host, bytes);
                }
                else if (to - from >= MinimumManagedSliceLength && ManagedRows.TryGet(host, desc, out var rows)) {
                    VisitManaged(rows, from, to, entities, userData, handler);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    void VisitManaged(ManagedRows rows, int from, int to, ReadOnlySpan<Entity> entities, in TData userData,
                        DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler)
                    {
                        for (var i = from; i < to;) {
                            ref var cursor = ref rows.Borrow(i, to, out var end);
                            do {
                                handler(entities[i], userData,
                                    ref c1Offset.Get(ref cursor),
                                    ref c2Offset.Get(ref cursor),
                                    ref c3Offset.Get(ref cursor),
                                    ref c4Offset.Get(ref cursor),
                                    ref c5Offset.Get(ref cursor),
                                    ref c6Offset.Get(ref cursor));
                                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
                            } while (++i < end && rows.IsCurrent);
                        }
                    }
                }
                else {
                    for (var i = from; i < to; i++) {
                        ref var byteRef = ref host.GetByteRef(i);
                        handler(entities[i], userData,
                            ref c1Offset.Get(ref byteRef),
                            ref c2Offset.Get(ref byteRef),
                            ref c3Offset.Get(ref byteRef),
                            ref c4Offset.Get(ref byteRef),
                            ref c5Offset.Get(ref byteRef),
                            ref c6Offset.Get(ref byteRef));
                    }
                }
            }, runner, barrier);

    #region CurrentThreadRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler)
        => query.ForSlice(handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSlice<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler)
        => query.ForSlice(userData, handler, CurrentThreadRunner.Instance, barrier: null);

    #endregion // CurrentThreadRunner

    #region ParallelRunner

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, ComponentHandlerWithEntity<C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((query, handler), static (args, barrier) =>
            args.query.ForSlice(args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForSliceOnParallel<TData, C1, C2, C3, C4, C5, C6>(
        this IEntityQuery query, in TData userData, DataComponentHandlerWithEntity<TData, C1, C2, C3, C4, C5, C6> handler)
        => RunnerBarrier.Run((query, userData, handler), static (args, barrier) =>
            args.query.ForSlice(args.userData, args.handler, ParallelRunner.Default, barrier));

    #endregion // ParallelRunner

    #endregion // ForSlice_WithEntity
}
