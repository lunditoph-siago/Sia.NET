using Sia.Reactors;

namespace Sia.Tests.Reactors;

public class MapperTests
{
    private readonly record struct ObjectId(int Value);

    [Fact]
    public void Mapper_FollowsCreationRemappingAndDestruction()
    {
        using var world = new World();
        var mapper = world.AcquireAddon<Mapper<ObjectId>>();
        var previous = new ObjectId(0);
        var current = new ObjectId(-1);

        var entity = world.Create(HList.From(Sid.From(previous)));
        Assert.Equal(entity, mapper[previous]);

        entity.SetSid(current);
        Assert.Equal(entity, mapper[current]);
        Assert.False(mapper.ContainsKey(previous));

        var replacement = world.Create(HList.From(Sid.From(current)));
        entity.Destroy();
        Assert.Equal(replacement, mapper[current]);
        replacement.Destroy();
        Assert.Empty(mapper);
    }
}
