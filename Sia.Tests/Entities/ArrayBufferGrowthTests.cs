using Row = Sia.HList<int, Sia.EmptyHList>;

namespace Sia.Tests.Entities;

public sealed class ArrayBufferGrowthTests
{
    [Fact]
    public void ExposedBuffer_CanGrowAndReturnToHostOperations()
    {
        using var world = new World();
        var host = world.GetArrayHost<Row>();
        var buffer = host.InnerHost.Buffer;

        buffer.Count = 17;
        Assert.Equal(17, buffer.Count);
        buffer.Count = 0;

        var entity = host.Create(HList.From(7));
        Assert.Equal(7, entity.Get<int>());
        entity.Destroy();
        Assert.True(world.ReleaseHost<WorldEntityHost<Row, ArrayEntityHost<Row>>>());
    }

    [Fact]
    public void FailedGrowth_PreservesExistingRowsAndClearsTheGrowthGuard()
    {
        using var world = new World();
        var host = world.GetArrayHost<Row>();
        var entity = host.Create(HList.From(7));
        var buffer = host.InnerHost.Buffer;

        Assert.Throws<OutOfMemoryException>(() => buffer.Count = Array.MaxLength + 1);

        Assert.Equal(1, buffer.Count);
        Assert.Equal(7, entity.Get<int>());
        var next = host.Create(HList.From(8));
        Assert.Equal(8, next.Get<int>());
        entity.Destroy();
        next.Destroy();
        Assert.True(world.ReleaseHost<WorldEntityHost<Row, ArrayEntityHost<Row>>>());
    }
}
