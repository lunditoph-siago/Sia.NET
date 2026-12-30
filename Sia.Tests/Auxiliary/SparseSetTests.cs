namespace Sia.Tests.Auxiliary;

public class SparseSetTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(256)]
    [InlineData(257)]
    public void RemovingAPageBoundary_PreservesOtherPagesAndAllowsReuse(int pageSize)
    {
        var set = new SparseSet<string?>(pageSize);
        var keys = new[] { 0, pageSize - 1, pageSize, 3 * pageSize + 1 }.Distinct().ToArray();
        foreach (var key in keys) set.Add(key, key == 0 ? null : key.ToString());

        Assert.True(set.Remove(pageSize));
        Assert.False(set.ContainsKey(pageSize));
        Assert.Throws<KeyNotFoundException>(() => set[pageSize]);
        Assert.True(set.TryGetValue(0, out var nullValue));
        Assert.Null(nullValue);
        foreach (var key in keys.Where(key => key != 0 && key != pageSize)) {
            Assert.True(set.TryGetValue(key, out var value));
            Assert.Equal(key.ToString(), value);
        }

        set.Clear();
        Assert.Empty(set);
        Assert.True(set.Add(pageSize, "reused"));
        Assert.Equal("reused", set[pageSize]);
        set.Clear();
    }

    [Fact]
    public void ReplacingAValue_PreservesEnumerationOrderAndInvalidatesTheOldPair()
    {
        var set = new SparseSet<string> { { 3, "third" }, { 2, "second" }, { 1, "first" } };
        var original = KeyValuePair.Create(2, "second");
        Assert.False(set.Add(2, "duplicate"));
        Assert.Equal("second", set[2]);
        var matched = set.Contains(original);
        Assert.True(matched);
        Assert.Equal(["third", "second", "first"], set.Select(item => item.Value));

        set[2] = "updated";
        var stalePairStillMatches = set.Contains(original);
        Assert.False(stalePairStillMatches);
        Assert.False(set.Remove(original));
        Assert.True(set.TryGetValue(2, out var value));
        Assert.Equal("updated", value);
        Assert.Equal([3, 2, 1], set.Select(item => item.Key));

        var updated = KeyValuePair.Create(2, "updated");
        Assert.True(set.Remove(updated));
        Assert.False(set.Remove(updated));
        Assert.Throws<KeyNotFoundException>(() => set[2]);
        Assert.Equal("first", set[1]);
        Assert.True(set.Remove(KeyValuePair.Create(3, "third")));
        Assert.True(set.Remove(KeyValuePair.Create(1, "first")));
        Assert.Empty(set);
    }

    [Fact]
    public void RemoveByKey_ReturnsTheStoredValueOnlyOnce()
    {
        var set = new SparseSet<int> { { 1, 10 } };
        Assert.True(set.Remove(1, out var value));
        Assert.Equal(10, value);
        Assert.False(set.Remove(1, out _));
        Assert.Empty(set);
    }
}
