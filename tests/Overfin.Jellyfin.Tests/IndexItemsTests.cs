using System;
using Overfin.Jellyfin;
using Xunit;

public class IndexItemsTests
{
    // An item in two libraries is listed in the same one whichever order
    // they come in.
    [Fact]
    public void LowerLibrary()
    {
        var a = Guid.Parse("10000000-0000-0000-0000-000000000000");
        var b = Guid.Parse("f0000000-0000-0000-0000-000000000000");
        Assert.Equal(a, IndexItems.Lower(a, b));
        Assert.Equal(a, IndexItems.Lower(b, a));
        Assert.Equal(b, IndexItems.Lower(b, b));
    }

    // A page starts at the first ID above `after`, whether or not `after`
    // is still in the library.
    [Fact]
    public void OrderStart()
    {
        var f = Guid.NewGuid();
        var order = new IdOrder([("a1", f), ("b2", f), ("c3", f)]);
        Assert.Equal(0, order.Start(null));
        Assert.Equal(0, order.Start(""));
        Assert.Equal(1, order.Start("a1"));
        Assert.Equal(1, order.Start("b"));
        Assert.Equal(2, order.Start("b2"));
        Assert.Equal(3, order.Start("c3"));
        Assert.Equal(3, order.Start("z"));
        Assert.Equal(0, new IdOrder([]).Start("a"));
    }

    // A reading's first page builds the order; the next ones reuse it
    // while it's young; an old one is built again.
    [Fact]
    public void OrderKeptBetweenPages()
    {
        var now = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
        var cache = new OrderCache(TimeSpan.FromMinutes(10), () => now);
        var built = 0;
        IdOrder Make()
        {
            built++;
            return new IdOrder([]);
        }

        var first = cache.Get(Make);
        Assert.Equal(1, built);
        Assert.Same(first, cache.Get(Make));
        now = now.AddMinutes(9);
        Assert.Same(first, cache.Get(Make));
        Assert.Equal(1, built);
        now = now.AddMinutes(2);
        var second = cache.Get(Make);
        Assert.NotSame(first, second);
        Assert.Equal(2, built);
        Assert.NotSame(second, cache.Build(Make));
        Assert.Equal(3, built);
    }

    // A reading's times are told once, at its last page, and only for a
    // reading that started.
    [Fact]
    public void ReadingTimesOnce()
    {
        var times = new ReadingTimes();
        Assert.Null(times.Summary());
        times.Start();
        times.Add(new PageTimes { Order = TimeSpan.FromSeconds(1), Lookup = TimeSpan.FromSeconds(2) }, 1000, TimeSpan.FromSeconds(4));
        times.Add(new PageTimes { Describe = TimeSpan.FromSeconds(3) }, 500, TimeSpan.FromSeconds(5));
        var summary = times.Summary();
        Assert.NotNull(summary);
        Assert.Contains("1500 items in 2 pages", summary);
        Assert.Contains("in the plugin 9.0 s", summary);
        Assert.Contains("order 1.0 s, item lookups 2.0 s", summary);
        Assert.Contains("facts and streams 3.0 s", summary);
        Assert.Contains("slowest page 5.0 s", summary);
        Assert.Null(times.Summary());
    }
}
