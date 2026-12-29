using System.Numerics;

namespace Sia.Tests.Auxiliary;

public class HListTests
{
    private sealed class HeadRecorder : IGenericHandler
    {
        public List<object> Values { get; } = [];

        public void Handle<T>(in T value) => Values.Add(value!);
    }

    private sealed class ListRecorder : IGenericStructHandler<IHList>
    {
        public List<IHList> Values { get; } = [];

        public void Handle<T>(in T value) where T : struct, IHList
            => Values.Add(value);
    }

    [Fact]
    public void HandleHead_VisitsOnlyTheFirstValueOfANonEmptyList()
    {
        var recorder = new HeadRecorder();
        EmptyHList.Default.HandleHead(recorder);
        Assert.Empty(recorder.Values);

        HList.From(1, "tail").HandleHead(recorder);
        Assert.Equal(1, Assert.Single(recorder.Values));
    }

    [Fact]
    public void ConcatAndRemove_PreserveTheOrderAndTypesOfRemainingValues()
    {
        var point = new Vector3(1, 2, 3);
        var left = HList.From("left", 1.0f);
        var right = HList.From(point, true);
        var recorder = new ListRecorder();

        left.Concat(right, recorder);
        Assert.False(left.Remove(-1.0f, recorder));
        Assert.True(left.Remove(1.0f, recorder));
        Assert.True(right.Remove(TypeProxy<bool>._, recorder));

        Assert.Equal<IHList>([
            HList.From("left", 1.0f, point, true),
            HList.From("left"),
            HList.From(point)
        ], recorder.Values);
    }
}
