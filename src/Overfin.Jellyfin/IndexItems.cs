using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Overfin.Jellyfin;

/// <summary>
/// An item as Overfin's index keeps it, with Jellyfin's own field names:
/// what the index needs and nothing else. Never a path: a film's file name
/// and the name of the folder it's in, a series' folder name.
/// </summary>
public sealed record IndexItem(
    string Id,
    string Type,
    string LibraryId,
    string Name,
    string SortName,
    int? ProductionYear,
    string? OfficialRating,
    Dictionary<string, string> ProviderIds,
    string? SeriesId,
    string? SeasonId,
    int? IndexNumber,
    int? IndexNumberEnd,
    int? ParentIndexNumber,
    string DateCreated,
    string? PremiereDate,
    float? CommunityRating,
    long? RunTimeTicks,
    string? FolderName,
    string? FileName,
    List<IndexStream>? MediaStreams,
    List<IndexSegment>? Segments = null);

/// <summary>An audio or subtitle track, as the index reads its languages;
/// or the video, as the index names it (its size, codec and range).</summary>
public sealed record IndexStream(
    int Index,
    string Type,
    string? Codec,
    string? Language,
    string? Title,
    int? Channels,
    bool IsDefault,
    bool IsForced,
    bool IsHearingImpaired,
    bool IsTextSubtitleStream,
    int? Width = null,
    int? Height = null,
    string? VideoRange = null);

/// <summary>A page of the index's items, and where the next starts.</summary>
public sealed record IndexPage(List<IndexItem> Items, string? Next);

/// <summary>Reads the library's items for Overfin's index.</summary>
internal static class IndexItems
{
    private static readonly BaseItemKind[] Kinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode];

    /// <summary>
    /// Every film, series, season and episode of every library, by ID, after
    /// `after` (an ID, or none for the start), at most `limit`. Ordered by
    /// ID, so items added or removed meanwhile never shift the pages.
    /// </summary>
    public static IndexPage Page(ILibraryManager library, string? after, int limit, Func<BaseItem, List<IndexSegment>?>? segments = null, Action<string>? log = null)
    {
        var page = Stopwatch.StartNew();
        if (after is null)
        {
            Times.Start();
        }

        // A reading starts with no `after`: the order is built then, once,
        // and its later pages reuse it, so a page costs its own items only.
        var order = after is null ? Orders.Build(() => Order(library)) : Orders.Get(() => Order(library));
        var t = new PageTimes { Order = page.Elapsed };
        var timedSegments = segments is null ? null : (Func<BaseItem, List<IndexSegment>?>)(x =>
        {
            var sw = Stopwatch.StartNew();
            var found = segments(x);
            t.Segments += sw.Elapsed;
            return found;
        });
        var items = new List<IndexItem>();
        string? last = null;
        for (var i = order.Start(after); i < order.Count; i++)
        {
            if (items.Count == limit)
            {
                Times.Add(t, items.Count, page.Elapsed);
                return new IndexPage(items, last);
            }

            var (id, folder) = order[i];
            last = id;
            var w = Stopwatch.StartNew();
            var item = library.GetItemById(Guid.ParseExact(id, "N"));
            t.Lookup += w.Elapsed;
            if (item is null)
            {
                continue;
            }

            w.Restart();
            var before = t.Segments;
            var it = Of(item, folder, timedSegments);
            t.Describe += w.Elapsed - (t.Segments - before);
            if (it is not null)
            {
                items.Add(it);
            }
        }

        Times.Add(t, items.Count, page.Elapsed);
        if (log is not null && Times.Summary() is { } summary)
        {
            log(summary);
        }

        return new IndexPage(items, null);
    }

    // Where a whole reading's time goes, logged at its last page.
    private static readonly ReadingTimes Times = new();

    // The order of a reading, kept between its pages.
    private static readonly OrderCache Orders = new(TimeSpan.FromMinutes(10), () => DateTime.UtcNow);

    // Every film, series, season and episode of every library, by ID.
    private static IdOrder Order(ILibraryManager library)
    {
        var all = new SortedDictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var folder in Libraries(library))
        {
            var ids = library.GetItemIds(new InternalItemsQuery { IncludeItemTypes = Kinds, Recursive = true, AncestorIds = [folder] });
            foreach (var id in ids)
            {
                // In two libraries: the one ByIds picks too (Lower).
                var key = id.ToString("N");
                all[key] = all.TryGetValue(key, out var other) ? Lower(other, folder) : folder;
            }
        }

        return new IdOrder(all.Select(kv => (kv.Key, kv.Value)).ToArray());
    }

    /// <summary>
    /// Of two libraries an item is in, the one it's listed in: the lower ID,
    /// whichever way it's read, so it doesn't change library between a full
    /// read and a read of changes.
    /// </summary>
    internal static Guid Lower(Guid a, Guid b) =>
        string.CompareOrdinal(a.ToString("N"), b.ToString("N")) <= 0 ? a : b;

    /// <summary>The items among ids that are still in a library.</summary>
    public static List<IndexItem> ByIds(ILibraryManager library, IEnumerable<Guid> ids, Func<BaseItem, List<IndexSegment>?>? segments = null)
    {
        var libraries = Libraries(library).ToHashSet();
        var items = new List<IndexItem>();
        foreach (var id in ids)
        {
            if (library.GetItemById(id) is not { } item)
            {
                continue;
            }

            var folder = library.GetCollectionFolders(item).Select(f => f.Id).Where(libraries.Contains).Aggregate(Guid.Empty, (a, b) => a == Guid.Empty ? b : Lower(a, b));
            if (folder != Guid.Empty && Of(item, folder, segments) is { } it)
            {
                items.Add(it);
            }
        }

        return items;
    }

    // Libraries are the server's collection folders.
    private static IEnumerable<Guid> Libraries(ILibraryManager library) =>
        library.GetVirtualFolders()
            .Select(f => Guid.TryParse(f.ItemId, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty);

    /// <summary>
    /// An item as the index keeps it, a film's or an episode's media
    /// segments by version with it when segments reads them; null for
    /// another kind.
    /// </summary>
    internal static IndexItem? Of(BaseItem item, Guid libraryId, Func<BaseItem, List<IndexSegment>?>? segments = null)
    {
        var type = item switch
        {
            Movie => "Movie",
            Series => "Series",
            Season => "Season",
            Episode => "Episode",
            _ => null,
        };
        if (type is null)
        {
            return null;
        }

        string? folderName = null, fileName = null;
        if (item is Movie)
        {
            (folderName, fileName) = (NameOf(DirectoryOf(item.Path)), NameOf(item.Path));
        }
        else if (item is Series)
        {
            folderName = NameOf(item.Path);
        }

        List<IndexStream>? streams = null;
        if (item is Movie or Episode)
        {
            var all = item.GetMediaStreams();
            streams = all
                .Where(s => s.Type is MediaStreamType.Audio or MediaStreamType.Subtitle)
                .Select(s => new IndexStream(s.Index, s.Type.ToString(), s.Codec, s.Language, s.Title, s.Channels,
                    s.IsDefault, s.IsForced, s.IsHearingImpaired, s.IsTextSubtitleStream))
                .ToList();
            // The picture: its first video stream in the file, for its name.
            var video = all.FirstOrDefault(s => s.Type == MediaStreamType.Video && !s.IsExternal);
            if (video is not null)
            {
                streams.Insert(0, new IndexStream(video.Index, video.Type.ToString(), video.Codec, null, null, null,
                    video.IsDefault, false, false, false, video.Width, video.Height, video.VideoRange.ToString()));
            }
        }

        Guid? seriesId = item switch { Episode e => e.SeriesId, Season s => s.SeriesId, _ => null };
        Guid? seasonId = item is Episode ep ? ep.SeasonId : null;
        return new IndexItem(
            item.Id.ToString("N"),
            type,
            libraryId.ToString("N"),
            item.Name ?? string.Empty,
            item.SortName ?? string.Empty,
            item.ProductionYear,
            item.OfficialRating,
            new Dictionary<string, string>(item.ProviderIds ?? new Dictionary<string, string>()),
            seriesId is { } sid && sid != Guid.Empty ? sid.ToString("N") : null,
            seasonId is { } eid && eid != Guid.Empty ? eid.ToString("N") : null,
            item.IndexNumber,
            (item as Episode)?.IndexNumberEnd,
            item.ParentIndexNumber,
            item.DateCreated.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
            item.PremiereDate?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
            item.CommunityRating,
            item.RunTimeTicks,
            folderName,
            fileName,
            streams,
            item is Movie or Episode ? segments?.Invoke(item) : null);
    }

    // The last name of a path, slashes or backslashes; null when there's none.
    internal static string? NameOf(string? path)
    {
        var p = path?.TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(p))
        {
            return null;
        }

        var i = p.LastIndexOfAny(['/', '\\']);
        return p[(i + 1)..];
    }

    internal static string? DirectoryOf(string? path)
    {
        var p = path?.TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(p))
        {
            return null;
        }

        var i = p.LastIndexOfAny(['/', '\\']);
        return i > 0 ? p[..i] : null;
    }
}

/// <summary>
/// The library's item IDs in ordinal order, each with the library it's
/// listed in: a reading's pages go through it.
/// </summary>
internal sealed class IdOrder
{
    private readonly (string Id, Guid Folder)[] _ids;

    public IdOrder((string Id, Guid Folder)[] ids) => _ids = ids;

    public int Count => _ids.Length;

    public (string Id, Guid Folder) this[int i] => _ids[i];

    /// <summary>Where the page after `after` starts: the first ID above it.</summary>
    public int Start(string? after)
    {
        if (after is null)
        {
            return 0;
        }

        int lo = 0, hi = _ids.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (string.CompareOrdinal(_ids[mid].Id, after) <= 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}

/// <summary>
/// One order kept for a while: built at a reading's first page, reused by
/// the next ones, built again once older than its lifetime. Items added
/// meanwhile come with the change feed, which a reading is followed by;
/// items gone are skipped when they're looked up.
/// </summary>
internal sealed class OrderCache
{
    private readonly TimeSpan _life;
    private readonly Func<DateTime> _now;
    private readonly object _lock = new();
    private IdOrder? _order;
    private DateTime _built;

    public OrderCache(TimeSpan life, Func<DateTime> now) => (_life, _now) = (life, now);

    /// <summary>A new order, kept.</summary>
    public IdOrder Build(Func<IdOrder> make)
    {
        var order = make();
        lock (_lock)
        {
            (_order, _built) = (order, _now());
        }

        return order;
    }

    /// <summary>The kept order while it's young enough, else a new one.</summary>
    public IdOrder Get(Func<IdOrder> make)
    {
        lock (_lock)
        {
            if (_order is not null && _now() - _built < _life)
            {
                return _order;
            }
        }

        return Build(make);
    }
}

/// <summary>Where one page's time went.</summary>
internal sealed class PageTimes
{
    public TimeSpan Order;
    public TimeSpan Lookup;
    public TimeSpan Describe;
    public TimeSpan Segments;
}

/// <summary>
/// Where a whole reading's time went, page by page, from its first page
/// to its last: inside the plugin by step, and outside it (the caller's
/// time between pages, the network).
/// </summary>
internal sealed class ReadingTimes
{
    private readonly object _lock = new();
    private Stopwatch? _wall;
    private readonly PageTimes _sum = new();
    private TimeSpan _pages;
    private TimeSpan _slowest;
    private int _count;
    private int _items;

    public void Start()
    {
        lock (_lock)
        {
            _wall = Stopwatch.StartNew();
            (_sum.Order, _sum.Lookup, _sum.Describe, _sum.Segments) = (default, default, default, default);
            (_pages, _slowest, _count, _items) = (default, default, 0, 0);
        }
    }

    public void Add(PageTimes t, int items, TimeSpan page)
    {
        lock (_lock)
        {
            _sum.Order += t.Order;
            _sum.Lookup += t.Lookup;
            _sum.Describe += t.Describe;
            _sum.Segments += t.Segments;
            _pages += page;
            _slowest = page > _slowest ? page : _slowest;
            _count++;
            _items += items;
        }
    }

    /// <summary>The reading's times, once, or null when no reading started.</summary>
    public string? Summary()
    {
        lock (_lock)
        {
            if (_wall is null)
            {
                return null;
            }

            var wall = _wall.Elapsed;
            _wall = null;
            static string S(TimeSpan d) => d.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
            return $"Index read: {_items} items in {_count} pages, {S(wall)} from first page to last: in the plugin {S(_pages)} " +
                $"(order {S(_sum.Order)}, item lookups {S(_sum.Lookup)}, facts and streams {S(_sum.Describe)}, segments {S(_sum.Segments)}; " +
                $"slowest page {S(_slowest)}), between pages {S(wall - _pages)}";
        }
    }
}
