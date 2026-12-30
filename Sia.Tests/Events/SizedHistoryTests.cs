namespace Sia.Tests.Events;

public class SizedHistoryTests
{
    private readonly record struct Change(int Value) : IEvent;

    [Fact]
    public void Capacity_PreservesNewestEventsAfterWraparound()
    {
        static EventPair<string, Change> Entry(int value) => new("score", new Change(value));

        using var history = new SizedHistory<string, Change>(capacity: 3);
        for (var i = 1; i <= 5; ++i) {
            history.Record("score", new Change(i));
        }

        Assert.Equal([Entry(3), Entry(4), Entry(5)], history);
        Assert.Equal(2, history.IndexOf(Entry(5)));
        Assert.Equal(-1, history.IndexOf(Entry(1)));
        EventPair<string, Change>[] copy = [Entry(-1), default, default, default, Entry(-2)];
        history.CopyTo(copy, 1);
        Assert.Equal([Entry(-1), Entry(3), Entry(4), Entry(5), Entry(-2)], copy);

        using var cursor = history.GetEnumerator();
        Assert.True(cursor.MoveNext());
        Assert.Equal(Entry(3), cursor.Current);
        history.Capacity = 2;
        Assert.Throws<InvalidOperationException>(() => cursor.MoveNext());
        Assert.Equal([Entry(4), Entry(5)], history.ToArray());

        history.Capacity = 4;
        history.Record("score", new Change(6));
        Assert.Equal([Entry(4), Entry(5), Entry(6)], history.ToArray());
        Assert.Equal(Entry(6), history.Last);
    }
}
