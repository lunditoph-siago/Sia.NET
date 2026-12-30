using System.Numerics;
using Sia.Reactors;

namespace Sia.Tests.Components;

public class BundleTests
{
    [Fact]
    public void DirectAndDynamicBundles_PreserveExistingAndGeneratedComponents()
    {
        using var world = new World();
        var transform = new Transform(new Vector3(-1, 0, 3), Quaternion.Identity, 0.5f);
        var gameObject = new GameObject(new Sid<ObjectId>(-7), "test");

        var direct = world.Create(HList.From(42)).AddBundle(transform).AddBundle(gameObject);
        var bundle = new DynBundle().AddBundle(transform).AddBundle(gameObject);
        var dynamicEntity = world.Create(HList.From(42)).AddBundle(bundle);

        Assert.All(new[] { direct, dynamicEntity }, entity => {
            Assert.Equal(42, entity.Get<int>());
            Assert.Equal(transform.Position, entity.Get<Position>());
            Assert.Equal(transform.Rotation, entity.Get<Rotation>());
            Assert.Equal(transform.Scale, entity.Get<Scale>());
            Assert.Equal(gameObject.Id, entity.Get<Sid<ObjectId>>());
            Assert.Equal(gameObject.Name, entity.Get<Name>());
        });
    }
}
