using System.Buffers;
using MemoryPack;
using Sia.Serialization.Binary;

namespace Sia.Tests.Serialization;

[MemoryPackable]
public partial record struct SerializedEntityLink(Entity? Target);

public class EntityHandleSerializationTests
{
    private sealed class CustomHost<T> : ArrayEntityHost<T> where T : struct, IHList;

    [Fact]
    public void Deserialize_RestoresCustomInnerHost()
    {
        using var source = new World();
        source.AcquireHost<HList<int, EmptyHList>, CustomHost<HList<int, EmptyHList>>>().Create(HList.From(42));
        var sequence = Serialize(source);

        using var restored = new World();
        BinaryWorldSerializer.Deserialize(ref sequence, restored);

        var host = Assert.IsType<WorldEntityHost<HList<int, EmptyHList>, CustomHost<HList<int, EmptyHList>>>>(
            Assert.Single(restored.Hosts));
        Assert.Equal(42, Assert.Single(host).Get<int>());
        Assert.Equal(1, restored.Count);
        Assert.Equal(0, sequence.Length);
    }

    [Fact]
    public void Deserialize_RemapsLiveHandlesAndPreservesNull()
    {
        using var source = new World();
        var target = source.Create(HList.From(42));
        source.Create(HList.From(new SerializedEntityLink(target)));
        source.Create(HList.From(new SerializedEntityLink(null)));

        var sequence = Serialize(source);
        using var restored = new World();
        BinaryWorldSerializer.Deserialize(ref sequence, restored);

        var entities = restored.Hosts.SelectMany(static host => host);
        var restoredTarget = entities.Single(entity => entity.Contains<int>());
        var links = entities.Where(entity => entity.Contains<SerializedEntityLink>())
            .Select(entity => entity.Get<SerializedEntityLink>().Target).ToArray();

        Assert.Equal(42, restoredTarget.Get<int>());
        Assert.Single(links, link => link is null);
        Assert.Equal(restoredTarget, Assert.Single(links, link => link.HasValue));
        Assert.Equal(0, sequence.Length);
    }

    [Fact]
    public void Deserialize_RollsBackUnresolvedReferencesAndAllowsRetry()
    {
        using var foreign = new World();
        using var source = new World();
        var missing = foreign.Create(HList.From(42));
        var link = source.Create(HList.From(new SerializedEntityLink(missing)));
        var sequence = Serialize(source);
        var start = sequence.Start;
        var length = sequence.Length;

        using var restored = new World();
        var existing = restored.Create(HList.From(-1L));
        var host = existing.Host;
        Assert.Throws<InvalidDataException>(() => BinaryWorldSerializer.Deserialize(ref sequence, restored));
        Assert.Equal(start, sequence.Start);
        Assert.Equal(length, sequence.Length);
        Assert.Same(host, Assert.Single(restored.Hosts));
        Assert.Equal(existing, Assert.Single(host));
        Assert.Equal(-1L, existing.Get<long>());
        Assert.Equal(1, restored.Count);

        var target = source.Create(HList.From(42));
        link.Set(new SerializedEntityLink(target));
        sequence = Serialize(source);
        BinaryWorldSerializer.Deserialize(ref sequence, restored);

        var entities = restored.Hosts.SelectMany(static item => item);
        var restoredTarget = Assert.Single(entities, entity => entity.Contains<int>());
        var restoredLink = Assert.Single(entities, entity => entity.Contains<SerializedEntityLink>());
        Assert.Equal(restoredTarget, restoredLink.Get<SerializedEntityLink>().Target);
        Assert.Equal(42, restoredTarget.Get<int>());
        Assert.Equal(existing, Assert.Single(host));
        Assert.Equal(3, restored.Count);
        Assert.Equal(0, sequence.Length);
    }

    private static ReadOnlySequence<byte> Serialize(World source)
    {
        var writer = new ArrayBufferWriter<byte>();
        BinaryWorldSerializer.Serialize(ref writer, source);
        return new ReadOnlySequence<byte>(writer.WrittenMemory);
    }
}
