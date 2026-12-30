using System.Numerics;

namespace Sia.Tests.Components;

public class TransformCommandTests
{
    [Fact]
    public void SetEuler_UpdatesTheBorrowedRotationWithoutMovingTheEntity()
    {
        using var world = new World();
        var entity = world.Create(Transform.BakedEntity);
        ref var rotation = ref entity.Get<Rotation>();

        Assert.Equal(Vector3.Zero, entity.Get<Position>().Value);
        world.Execute(entity, new Transform.SetEuler(Vector3.UnitY * 90));
        AssertRotation(new Quaternion(0, 0.707107f, 0, 0.707107f), rotation.Value);

        world.Execute(entity, new Transform.SetEuler(new Vector3(90, -90, 0)));
        AssertRotation(new Quaternion(0.5f, -0.5f, 0.5f, 0.5f), rotation.Value);
        Assert.Equal(Vector3.Zero, entity.Get<Position>().Value);
    }

    private static void AssertRotation(Quaternion expected, Quaternion actual)
    {
        const float epsilon = 1e-6f;
        Assert.Equal(expected.X, actual.X, epsilon);
        Assert.Equal(expected.Y, actual.Y, epsilon);
        Assert.Equal(expected.Z, actual.Z, epsilon);
        Assert.Equal(expected.W, actual.W, epsilon);
    }
}
