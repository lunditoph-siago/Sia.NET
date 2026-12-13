using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

internal static class EntityExtensionsCommon
{
    public const int MinimumTypedSliceLength = 64;

    public interface IComponentSlice
    {
        void Visit<TRow>(IEntityHost host, EntityDescriptor desc, int from, int to, ManagedRows rows);
    }

    public static void VisitSlice<TSlice>(IEntityHost host, in TSlice slice, int from, int to)
        where TSlice : struct, IComponentSlice
    {
        var desc = host.Descriptor;
        if (from == to) return;

        if (to - from < MinimumTypedSliceLength) {
            slice.Visit<byte>(host, desc, from, to, default);
            return;
        }

        // Separate the delegate profiles of different layouts in the hot loop.
        var range = new SliceRange<TSlice>(host, desc, from, to, slice);
        desc.HandleType(ref range);
    }

    private readonly struct SliceRange<TSlice>(IEntityHost host, EntityDescriptor desc, int from, int to, TSlice slice)
        : IGenericStructTypeHandler<IHList> where TSlice : struct, IComponentSlice
    {
        public void Handle<TEntity>() where TEntity : struct, IHList
        {
            var rows = new ManagedRows(host);
            rows.Handle<TEntity>();
            slice.Visit<TEntity>(host, desc, from, to, rows);
        }
    }

    public readonly struct ComponentSlice<C1>(ComponentHandler<C1> handler) : IComponentSlice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Visit<TRow>(IEntityHost host, EntityDescriptor desc, int from, int to, ManagedRows rows)
        {
            var c1Offset = desc.GetOffset<C1>();
            var size = desc.MemorySize;

            if (host.TryGetSequentialBytes(out var bytes)) {
                VisitSequential(bytes, from, to, handler);
                GuardSequentialBytes(host, bytes);

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                void VisitSequential(scoped Span<byte> bytes, int from, int to, ComponentHandler<C1> handler)
                {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
                    ref var c1 = ref c1Offset.Get(ref first);
                    var stride = typeof(TRow) == typeof(byte) ? (nint)size : Unsafe.SizeOf<TRow>();
                    var end = to * stride;
                    for (var offset = from * stride; offset < end; offset += stride) {
                        handler(ref Unsafe.AddByteOffset(ref c1, offset));
                    }
                }
            }
            else if (rows.IsAvailable) {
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
        }
    }

    public readonly struct ComponentSlice<C1, C2>(ComponentHandler<C1, C2> handler) : IComponentSlice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Visit<TRow>(IEntityHost host, EntityDescriptor desc, int from, int to, ManagedRows rows)
        {
            var c1Offset = desc.GetOffset<C1>();
            var c2Offset = desc.GetOffset<C2>();
            var size = desc.MemorySize;

            if (host.TryGetSequentialBytes(out var bytes)) {
                VisitSequential(bytes, from, to, handler);
                GuardSequentialBytes(host, bytes);

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                void VisitSequential(scoped Span<byte> bytes, int from, int to, ComponentHandler<C1, C2> handler)
                {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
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
            else if (rows.IsAvailable) {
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
        }
    }

    public readonly struct ComponentSlice<C1, C2, C3>(ComponentHandler<C1, C2, C3> handler) : IComponentSlice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Visit<TRow>(IEntityHost host, EntityDescriptor desc, int from, int to, ManagedRows rows)
        {
            var c1Offset = desc.GetOffset<C1>();
            var c2Offset = desc.GetOffset<C2>();
            var c3Offset = desc.GetOffset<C3>();
            var size = desc.MemorySize;

            if (host.TryGetSequentialBytes(out var bytes)) {
                VisitSequential(bytes, from, to, handler);
                GuardSequentialBytes(host, bytes);

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                void VisitSequential(scoped Span<byte> bytes, int from, int to, ComponentHandler<C1, C2, C3> handler)
                {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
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
            else if (rows.IsAvailable) {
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
        }
    }

    public readonly struct ComponentSlice<C1, C2, C3, C4>(ComponentHandler<C1, C2, C3, C4> handler) : IComponentSlice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Visit<TRow>(IEntityHost host, EntityDescriptor desc, int from, int to, ManagedRows rows)
        {
            var c1Offset = desc.GetOffset<C1>();
            var c2Offset = desc.GetOffset<C2>();
            var c3Offset = desc.GetOffset<C3>();
            var c4Offset = desc.GetOffset<C4>();
            var size = desc.MemorySize;

            if (host.TryGetSequentialBytes(out var bytes)) {
                VisitSequential(bytes, from, to, handler);
                GuardSequentialBytes(host, bytes);

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                void VisitSequential(scoped Span<byte> bytes, int from, int to, ComponentHandler<C1, C2, C3, C4> handler)
                {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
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
            else if (rows.IsAvailable) {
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
        }
    }

    public readonly struct ComponentSlice<C1, C2, C3, C4, C5>(ComponentHandler<C1, C2, C3, C4, C5> handler) : IComponentSlice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Visit<TRow>(IEntityHost host, EntityDescriptor desc, int from, int to, ManagedRows rows)
        {
            var c1Offset = desc.GetOffset<C1>();
            var c2Offset = desc.GetOffset<C2>();
            var c3Offset = desc.GetOffset<C3>();
            var c4Offset = desc.GetOffset<C4>();
            var c5Offset = desc.GetOffset<C5>();
            var size = desc.MemorySize;

            if (host.TryGetSequentialBytes(out var bytes)) {
                VisitSequential(bytes, from, to, handler);
                GuardSequentialBytes(host, bytes);

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                void VisitSequential(scoped Span<byte> bytes, int from, int to, ComponentHandler<C1, C2, C3, C4, C5> handler)
                {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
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
            else if (rows.IsAvailable) {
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
        }
    }

    public readonly struct ComponentSlice<C1, C2, C3, C4, C5, C6>(ComponentHandler<C1, C2, C3, C4, C5, C6> handler) : IComponentSlice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Visit<TRow>(IEntityHost host, EntityDescriptor desc, int from, int to, ManagedRows rows)
        {
            var c1Offset = desc.GetOffset<C1>();
            var c2Offset = desc.GetOffset<C2>();
            var c3Offset = desc.GetOffset<C3>();
            var c4Offset = desc.GetOffset<C4>();
            var c5Offset = desc.GetOffset<C5>();
            var c6Offset = desc.GetOffset<C6>();
            var size = desc.MemorySize;

            if (host.TryGetSequentialBytes(out var bytes)) {
                VisitSequential(bytes, from, to, handler);
                GuardSequentialBytes(host, bytes);

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                void VisitSequential(scoped Span<byte> bytes, int from, int to, ComponentHandler<C1, C2, C3, C4, C5, C6> handler)
                {
                    ref var first = ref MemoryMarshal.GetReference(bytes);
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
            else if (rows.IsAvailable) {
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
        }
    }

    public ref struct ManagedRows(IEntityHost host) : IGenericStructTypeHandler<IHList>
    {
        private ref readonly Array? _retainedArray;
        private Array? _snapshot;

        public static bool TryGet(IEntityHost host, EntityDescriptor desc, out ManagedRows rows)
        {
            rows = new(host);
            desc.HandleType(ref rows);
            return rows.IsAvailable;
        }

        public void Handle<TEntity>() where TEntity : struct, IHList
        {
            if (BufferEntityHost<TEntity, ArrayBuffer<TEntity>>.GetManagedSliceBuffer(host) is { } buffer) {
                _retainedArray = ref buffer.RetainedArray;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Borrow(int start, int to, out int end)
        {
            // Read before borrowing. The first borrow of a rental can itself change the retained array.
            _snapshot = Volatile.Read(in _retainedArray);
            end = _snapshot is null ? start + 1 : Math.Min(to, _snapshot.Length);
            return ref host.GetByteRef(start);
        }

        public readonly bool IsAvailable => !Unsafe.IsNullRef(in _retainedArray);

        public readonly bool IsCurrent => ReferenceEquals(_snapshot, Volatile.Read(in _retainedArray));
    }

    public readonly struct RecordData<TRecorder, TResult>(TRecorder recorder, RecordingOutput<TResult> output)
    {
        public readonly TRecorder Recorder = recorder;
        public readonly RecordingOutput<TResult> Output = output;
    }

    public readonly struct RecordData<TData, TRecorder, TResult>(
        in TData userData, TRecorder recorder, RecordingOutput<TResult> output)
    {
        public readonly TData UserData = userData;
        public readonly TRecorder Recorder = recorder;
        public readonly RecordingOutput<TResult> Output = output;
    }

    public readonly struct EntityRecordData<TData, TResult>(
        in TData userData, EntityRecorder<TData, TResult> recorder, RecordingOutput<TResult> output)
    {
        public readonly TData UserData = userData;
        public readonly EntityRecorder<TData, TResult> Recorder = recorder;
        public readonly RecordingOutput<TResult> Output = output;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GuardSpanLength<TResult>(scoped Span<TResult> span, int requiredSize)
    {
        if ((uint)span.Length < (uint)requiredSize) {
            throw new ArgumentException("Span length is not sufficient");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GuardSequentialBytes(IEntityHost host, scoped Span<byte> bytes)
    {
        if (host.TryGetSequentialBytes(out var current)
            && !Unsafe.AreSame(
                ref MemoryMarshal.GetReference(current),
                ref MemoryMarshal.GetReference(bytes))) {
            throw new InvalidOperationException(
                "Entity host storage was reallocated during the iteration");
        }
    }

#pragma warning disable CS8500 // Recording borrows a pinned Span<TResult>, including managed result types.
    public readonly ref struct RecordingScope<TResult, TRunner>
        where TRunner : IRunner
    {
        private readonly RunnerBarrier? _callerBarrier;

        public RecordingScope(Span<TResult> destination, int count, TRunner runner, RunnerBarrier? barrier)
        {
            GuardSpanLength(destination, count);
            DirectDestination = destination[..count];
            if (DirectDestination.IsEmpty) return;

            var inline = runner is CurrentThreadRunner
                || runner is ParallelRunner parallel && parallel.GetType() == typeof(ParallelRunner) && parallel.IsCurrentWorker;
            Runner = new(inline ? CurrentThreadRunner.Instance : runner, count);
            if (!inline && barrier != null) {
                barrier.AddParticipants(1);
                _callerBarrier = barrier;
            }
        }

        public bool IsEmpty => DirectDestination.IsEmpty;
        public ScopedRecordingRunner Runner { get; }
        public Span<TResult> DirectDestination { get; }

        public unsafe RecordingOutput<TResult> GetOutput(TResult* pointer, int* index)
            => new(pointer, Runner.IsInline ? index : null, DirectDestination.Length);

        public void Dispose() => _callerBarrier?.Signal();
    }

    [ThreadStatic]
    private static int s_outputIndex;

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowRecordingOverflow()
        => throw new InvalidOperationException("Recording exceeded the destination length");

    public readonly unsafe struct RecordingOutput<TResult>(TResult* pointer, int* cursor, int length)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref TResult Next()
        {
            var index = cursor == null ? s_outputIndex++ : ++*cursor;
            if ((uint)index >= (uint)length) ThrowRecordingOverflow();
            return ref pointer[index];
        }
    }

    public readonly struct ScopedRecordingRunner(IRunner runner, int count) : IRunner
    {
        public readonly int Count = count;
        public bool IsInline => runner is CurrentThreadRunner;

        public void Run<TData>(int taskCount, in TData data, GroupAction<TData> action, RunnerBarrier? barrier)
        {
            if (IsInline) {
                action(data, (0, taskCount));
                return;
            }
            if (runner is ParallelRunner parallel && parallel.GetType() == typeof(ParallelRunner)) {
                RunnerBarrier.Run((parallel, taskCount, data, action), static (job, done) =>
                    job.parallel.Run(job.taskCount, (job.data, job.action),
                        static (in args, range) => Invoke(args.data, args.action, range, range.Item1), done));
                return;
            }

            var lease = new RecordingLease<TData>(taskCount, data, action);
            var completion = new RunnerBarrier(isOwned: true);
            try {
                runner.Run(taskCount, lease, static (in lease, range) => lease.Run(range), completion);
            }
            catch {
                try {
                    lease.Close();
                }
                catch (ThreadInterruptedException) { }
                completion.RequestCallbackCompletion();
                throw;
            }

            int totalCompleted;
            try {
                completion.Wait();
            }
            finally {
                totalCompleted = lease.Close();
            }
            if (totalCompleted != taskCount) {
                throw new InvalidOperationException("The runner did not complete the recording work");
            }
        }

        private static void Invoke<TData>(in TData data, GroupAction<TData> action, (int, int) range, int offset)
        {
            var previous = s_outputIndex;
            s_outputIndex = offset;
            try {
                action(data, range);
            }
            finally {
                s_outputIndex = previous;
            }
        }

        private sealed class RecordingLease<TData>(int count, in TData data, GroupAction<TData> action)
        {
            private const int Closed = int.MinValue;
            private TData _data = data;
            private int _state;
            private int _completed;
            private long _reserved;

            private bool TryEnter()
            {
                while (true) {
                    var state = Volatile.Read(ref _state);
                    if (state < 0) return false;
                    if (Interlocked.CompareExchange(ref _state, state + 1, state) == state) return true;
                }
            }

            public void Run((int, int) range)
            {
                if (!TryEnter()) return;
                try {
                    var (from, to) = range;
                    if ((uint)from > (uint)to || (uint)to > (uint)count) {
                        throw new ArgumentOutOfRangeException(nameof(range));
                    }

                    // Custom runners can dispatch ranges out of order or more than once.
                    var length = to - from;
                    var end = Interlocked.Add(ref _reserved, length);
                    if (end > count) ThrowRecordingOverflow();
                    Invoke(_data, action, range, (int)end - length);
                    Interlocked.Add(ref _completed, length);
                }
                finally {
                    Interlocked.Decrement(ref _state);
                }
            }

            public int Close()
            {
                Interlocked.Or(ref _state, Closed);
                ThreadInterruptedException? interruption = null;
                var spinner = new SpinWait();
                while (Volatile.Read(ref _state) != Closed) {
                    try {
                        spinner.SpinOnce();
                    }
                    catch (ThreadInterruptedException exception) {
                        interruption ??= exception;
                    }
                }
                _data = default!;
                if (interruption != null) {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(interruption);
                }
                return Volatile.Read(ref _completed);
            }
        }

        public void Run(Action action, RunnerBarrier? barrier)
            => Run(1, action, static (in Action callback, (int, int) _) => callback(), barrier);

        public void Run<TData>(in TData data, InAction<TData> action, RunnerBarrier? barrier)
            => Run(1, (data, action),
                static (in (TData Data, InAction<TData> Action) entry, (int, int) _) => entry.Action(entry.Data), barrier);

        public void Run(int taskCount, GroupAction action, RunnerBarrier? barrier)
            => Run(taskCount, action, static (in GroupAction callback, (int, int) range) => callback(range), barrier);

        public void Dispose() { }
    }
#pragma warning restore CS8500
}
