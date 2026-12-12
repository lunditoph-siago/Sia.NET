using ManagedRow = Sia.HList<string, Sia.HList<int, Sia.EmptyHList>>;
using PlainRow = Sia.HList<int, Sia.EmptyHList>;

namespace Sia.Tests.Entities;

public class SliceRangeTests
{
    private sealed class SplitRunner : IRunner
    {
        public void Run(Action action, RunnerBarrier? barrier) => action();

        public void Run<TData>(in TData data, InAction<TData> action, RunnerBarrier? barrier)
            => action(data);

        public void Run(int count, GroupAction action, RunnerBarrier? barrier)
            => Run(count, action, static (in GroupAction visit, (int, int) range) => visit(range), barrier);

        public void Run<TData>(int count, in TData data, GroupAction<TData> action, RunnerBarrier? barrier)
        {
            action(data, (0, 1));
            action(data, (1, 1));
            action(data, (1, count - 1));
            action(data, (count - 1, count));
        }

        public void Dispose() { }
    }

    [Fact]
    public void PartitionedSlices_KeepLocalSlotsAndGlobalOutputAcrossEmptyHosts()
    {
        using var world = new World();
        using var runner = new SplitRunner();
        var first = world.Create(HList.From(0));
        var second = world.Create(HList.From(1));
        world.GetArrayHost<HList<int, HList<long, EmptyHList>>>();
        var managed = world.GetArrayHost<ManagedRow>();
        var rows = Enumerable.Range(2, 66).Select(i => managed.Create(HList.From("kept", i))).ToArray();
        var query = world.Query(Matchers.Any);

        // The middle partition starts at slot 1 and spans 64 managed rows on the host.
        managed.ForSlice(10, static (in int add, ref int value) => value += add, runner, null);
        var values = new int[rows.Length];
        managed.RecordSlices(values, static (ref int value, out int result) => result = value, runner, null);
        Assert.Equal(Enumerable.Range(12, 66), values);
        var hostEntities = new Entity[rows.Length];
        managed.Record(hostEntities, runner, null);
        Assert.Equal(rows, hostEntities);

        // On the query it runs from the second plain row through the empty host into the managed one.
        var visited = new List<Entity>();
        query.ForSlice(2, (Entity entity, in int factor, ref int value) => {
            visited.Add(entity);
            value *= factor;
        }, runner, null);
        Assert.Equal(new[] { first, second }.Concat(rows), visited);
        var queryEntities = new Entity[query.Count];
        query.Record(queryEntities, runner, null);
        Assert.Equal(visited, queryEntities);

        var results = new (Entity, int)[query.Count];
        query.RecordSlices(results, 1,
            static (Entity entity, in int add, ref int value, out (Entity, int) result) => result = (entity, value + add),
            runner, null);
        Assert.Equal(new[] { (first, 1), (second, 3) }.Concat(rows.Select((e, i) => (e, 25 + i * 2))), results);
        Assert.All(rows, e => Assert.Equal("kept", e.Get<string>()));
    }

    [Fact]
    public void ParallelRecordingPreservesEntityAndComponentOrderAcrossLayouts()
    {
        using var world = new World();
        using var runner = new ParallelRunner(2);
        var entities = new List<Entity>();
        for (var i = 0; i < 80; i++) {
            entities.Add(world.CreateUnmanaged(HList.From(i, 2L, (byte)3, 4f, 5d, (short)6)));
        }
        for (var i = 80; i < 256; i++) {
            entities.Add(world.Create(HList.From("kept", (short)6, 5d, 4f, (byte)3, 2L, i)));
        }

        var output = new (Entity, int)[entities.Count];
        world.Query(Matchers.Any).RecordSlices(output, 10,
            static (Entity entity, in int delta, ref int index, ref long a, ref byte b,
                ref float c, ref double d, ref short e, out (Entity, int) result) => {
                index += delta;
                result = (entity, index + (int)(a + b + c + d + e));
            }, runner, null);

        Assert.Equal(entities.Select((entity, i) => (entity, i + 30)), output);
        Assert.Equal(Enumerable.Range(10, entities.Count), entities.Select(e => e.Get<int>()));
    }

    private struct CountingHandler : ISliceHandler<int>
    {
        public int Count;

        public void Handle(ref int value)
        {
            if (++Count == 3) throw new InvalidOperationException();
            value = Count;
        }
    }

    [Fact]
    public void StructHandler_WritesBackProgressEvenWhenTheManagedVisitThrows()
    {
        using var world = new World();
        var first = world.Create(HList.From(0));
        var rows = Enumerable.Range(0, 64).Select(_ => world.Create(HList.From("kept", 0))).ToArray();
        var query = world.Query(Matchers.Of<int>());
        var handler = new CountingHandler();

        Assert.Throws<InvalidOperationException>(() => query.ForSlice<int, CountingHandler>(ref handler));

        Assert.Equal(3, handler.Count);
        Assert.Equal(1, first.Get<int>());
        Assert.Equal(2, rows[0].Get<int>());
        Assert.All(rows.Skip(1), e => Assert.Equal(0, e.Get<int>()));
    }

    private sealed class SequentialHost : ArrayEntityHost<PlainRow>, IEntityHost
    {
        public bool Borrowed { get; private set; }

        EntityDescriptor IEntityHost.Descriptor => Borrowed
            ? throw new InvalidOperationException("Descriptor read after borrowing sequential bytes.")
            : Descriptor;

        bool IEntityHost.TryGetSequentialBytes(out Span<byte> bytes)
            => Borrowed = TryGetSequentialBytes(out bytes);

        ref byte IEntityHost.GetByteRef(int slot)
        {
            Borrowed = true;
            return ref GetByteRef(slot);
        }
    }

    [Fact]
    public void GetBytesResolvesSizeBeforeBorrowingTheRow()
    {
        using var host = new SequentialHost();
        host.Create(HList.From(7));
        var expectedSize = host.Descriptor.MemorySize;
        var bytes = host.GetBytes(0);
        Assert.True(host.Borrowed);
        Assert.Equal(expectedSize, bytes.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Slice_ResolvesLayoutBeforeBorrowingBytes(bool useQuery)
    {
        using var world = new World();
        var host = world.AcquireHost<PlainRow, SequentialHost>();
        host.Create(HList.From(7));
        if (useQuery) world.Query(Matchers.Any).ForSlice(static (ref int value) => value++);
        else host.ForSlice(static (ref int value) => value++);

        Assert.True(host.InnerHost.Borrowed);
        Assert.Equal(8, host.InnerHost.GetRef(0).Head);
    }

    private sealed class CustomHost : ArrayEntityHost<ManagedRow>, IEntityHost
    {
        public int Reads { get; private set; }

        ref byte IEntityHost.GetByteRef(int slot)
        {
            Reads++;
            return ref GetByteRef(slot);
        }
    }

    [Fact]
    public void ManagedSlices_RespectDerivedHostAccessors()
    {
        using var world = new World();
        var inner = new CustomHost();
        var host = world.AddHost(w => new WorldEntityHost<ManagedRow, ArrayEntityHost<ManagedRow>>(w, inner));
        for (var i = 0; i < 64; i++) host.Create(HList.From("kept", i));

        var before = inner.Reads;
        world.Query(Matchers.Any).ForSlice(static (ref int value) => value++);
        Assert.Equal(64, inner.Reads - before);
        var results = new int[64];
        host.RecordSlices(results, static (ref int value, out int result) => result = value);
        Assert.Equal(128, inner.Reads - before);
        Assert.Equal(Enumerable.Range(1, 64), results);
    }
}
