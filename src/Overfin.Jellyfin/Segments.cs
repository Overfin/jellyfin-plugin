using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Overfin.Jellyfin;

/// <summary>One of a version's media segments (skip markers): its media source, Jellyfin's type, its times in ticks.</summary>
public sealed record IndexSegment(string SourceId, string Type, long StartTicks, long EndTicks);

/// <summary>
/// Reads films' and episodes' media segments, by version, for Overfin
/// (in pages of their own, and with the items it reads by ID), and notes in the change feed the items
/// whose segments changed when a task that makes them ends (Jellyfin's
/// segment scan, Intro Skipper's).
/// </summary>
public sealed class SegmentReader(ILibraryManager library, IMediaSegmentManager segments)
{
    /// <summary>The most segments a version keeps.</summary>
    public const int MaxPerVersion = 64;

    /// <summary>
    /// The digest of each film's and episode's segments as last read in
    /// pages (Page) or by the watch: what the watch tells changes from.
    /// </summary>
    internal ConcurrentDictionary<Guid, string> Known { get; } = new();

    /// <summary>
    /// An item's segments, by version; null for an item of another kind.
    /// withAlternates, when given, holds the items (of a page) that have
    /// alternate versions: the others are their only version.
    /// </summary>
    public List<IndexSegment>? Of(BaseItem item, IReadOnlySet<Guid>? withAlternates = null)
    {
        if (item is not (MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Episode))
        {
            return null;
        }

        var list = new List<IndexSegment>();
        foreach (var owner in withAlternates is null || withAlternates.Contains(item.Id) ? Versions(item) : [item])
        {
            var source = owner.Id.ToString("N");
            var found = segments.GetSegmentsAsync(owner, null, library.GetLibraryOptions(owner)).GetAwaiter().GetResult();
            foreach (var s in found.Take(MaxPerVersion))
            {
                list.Add(new IndexSegment(source, s.Type.ToString(), s.StartTicks, s.EndTicks));
            }
        }

        return list;
    }

    /// <summary>Those of ids that have alternate versions, in one call.</summary>
    internal IReadOnlySet<Guid> WithAlternates(IReadOnlyList<Guid> ids) =>
        ids.Count == 0 ? new HashSet<Guid>() : library.GetItemIdsWithAlternateVersions(ids);

    /// <summary>
    /// An item's versions, each an item of its own with its own segments,
    /// whose IDs are its media sources' IDs: the item, then its linked and
    /// local alternate versions. From the item's own lists, not its media
    /// sources, whose descriptions (every track) took 97% of the time.
    /// </summary>
    internal IEnumerable<BaseItem> Versions(BaseItem item)
    {
        var seen = new HashSet<Guid> { item.Id };
        yield return item;
        if (item is not Video video)
        {
            yield break;
        }

        foreach (var linked in library.GetLinkedAlternateVersions(video))
        {
            if (seen.Add(linked.Id))
            {
                yield return linked;
            }
        }

        foreach (var id in library.GetLocalAlternateVersionIds(video))
        {
            if (seen.Add(id) && library.GetItemById(id) is { } local)
            {
                yield return local;
            }
        }
    }

    /// <summary>
    /// Every film's and episode's segments, by ID, after `after` (an ID, or
    /// none for the start), at most `limit` items: those with none too, so
    /// a reader can drop what it kept. Apart from the index, whose full
    /// read they slowed most (one or more of Jellyfin's lookups per
    /// version); the order is built at a reading's first page and reused.
    /// </summary>
    public SegmentsPage Page(string? after, int limit, Action<string>? log = null)
    {
        var page = Stopwatch.StartNew();
        if (after is null)
        {
            _times.Start();
        }

        var order = after is null ? _orders.Build(Order) : _orders.Get(Order);
        var t = new PageTimes { Order = page.Elapsed };
        var items = new List<ItemSegments>();
        var start = order.Start(after);
        // Which of the page's items have alternate versions, in one call:
        // asking each item for its versions took most of the time left.
        var withAlternates = WithAlternates(Enumerable.Range(start, Math.Min(limit, order.Count - start)).Select(i => Guid.ParseExact(order[i].Id, "N")).ToList());
        for (var i = start; i < order.Count; i++)
        {
            if (items.Count == limit)
            {
                _times.Add(t, items.Count, page.Elapsed);
                return new SegmentsPage(items, items[^1].Id);
            }

            var w = Stopwatch.StartNew();
            var item = library.GetItemById(Guid.ParseExact(order[i].Id, "N"));
            t.Lookup += w.Elapsed;
            w.Restart();
            if (item is not null && Of(item, withAlternates) is { } list)
            {
                items.Add(new ItemSegments(order[i].Id, list));
                Known[item.Id] = SegmentRules.Digest(list);
            }

            t.Describe += w.Elapsed;
        }

        _times.Add(t, items.Count, page.Elapsed);
        if (log is not null && _times.Summary() is { } summary)
        {
            log(summary);
        }

        return new SegmentsPage(items, null);
    }

    // Where a whole reading of segments' time goes, logged at its last page.
    private readonly ReadingTimes _times = new("Segments", "segments");

    private readonly OrderCache _orders = new(TimeSpan.FromMinutes(10), () => DateTime.UtcNow);

    // Every film and episode, by ID.
    private IdOrder Order() =>
        new(library.GetItemIds(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode], Recursive = true })
            .Select(id => id.ToString("N"))
            .Order(StringComparer.Ordinal)
            .Select(id => (id, Guid.Empty))
            .ToArray());
}

/// <summary>A film's or an episode's segments, by version.</summary>
public sealed record ItemSegments(string Id, List<IndexSegment> Segments);

/// <summary>A page of segments, and the ID the next one starts after.</summary>
public sealed record SegmentsPage(List<ItemSegments> Items, string? Next);

/// <summary>
/// Notes items whose segments changed, once the tasks that make them end:
/// every film and episode is read again (in the background), and those
/// whose segments differ from the last read go into the change feed. It
/// doesn't read them at start: it learns them from Overfin's own reading
/// of segments in pages, which follows its full read after Jellyfin starts
/// (both read the same items; reading them twice took about 300 s more).
/// An item not learned yet is noted when it has segments.
/// </summary>
public sealed class SegmentWatch(ILibraryManager library, SegmentReader reader, ChangeFeed feed, ITaskManager tasks, ILogger<SegmentWatch> log) : BackgroundService
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        tasks.TaskCompleted += Completed;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _wake.WaitAsync(stoppingToken).ConfigureAwait(false);
                // A failed read (the database, an item) is logged and the
                // next task's end reads again: nothing escapes a background
                // task, which could stop Jellyfin.
                try
                {
                    Read(stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.LogError(e, "Overfin: reading the media segments again failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            tasks.TaskCompleted -= Completed;
        }
    }

    private void Completed(object? sender, TaskCompletionEventArgs e)
    {
        if (SegmentRules.MakesSegments(e.Task.ScheduledTask.Key, e.Task.Name) && _wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already woken.
            }
        }
    }

    private void Read(CancellationToken ct)
    {
        var took = Stopwatch.StartNew();
        log.LogInformation("Overfin: a task made media segments: reading every film's and episode's, to tell which changed");
        var ids = library.GetItemIds(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode], Recursive = true });
        var changed = 0;
        foreach (var chunk in ids.Chunk(500))
        {
            var withAlternates = reader.WithAlternates(chunk);
            foreach (var id in chunk)
            {
                ct.ThrowIfCancellationRequested();
                if (library.GetItemById(id) is not { } item || reader.Of(item, withAlternates) is not { } list)
                {
                    continue;
                }

                var digest = SegmentRules.Digest(list);
                var had = reader.Known.TryGetValue(id, out var before);
                reader.Known[id] = digest;
                if (had ? before != digest : list.Count > 0)
                {
                    feed.Note(id, false);
                    changed++;
                }
            }
        }

        log.LogInformation("Overfin: media segments of {Count} items read in {Seconds:0.0} s, changed for {Changed}",
            ids.Count, took.Elapsed.TotalSeconds, changed);
    }
}

/// <summary>What needs nothing of Jellyfin in reading segments.</summary>
internal static class SegmentRules
{
    /// <summary>Whether a task makes media segments: Jellyfin's scan, Intro Skipper's detections.</summary>
    internal static bool MakesSegments(string? key, string? name)
    {
        var s = (key + " " + name).ToLowerInvariant();
        return s.Contains("segment", StringComparison.Ordinal) || s.Contains("intro", StringComparison.Ordinal) ||
            s.Contains("credit", StringComparison.Ordinal) || s.Contains("recap", StringComparison.Ordinal);
    }


    /// <summary>A digest of an item's segments, to tell when they change.</summary>
    internal static string Digest(IEnumerable<IndexSegment> list) =>
        string.Join(';', list.OrderBy(s => s.SourceId, StringComparer.Ordinal).ThenBy(s => s.StartTicks).Select(s => $"{s.SourceId},{s.Type},{s.StartTicks},{s.EndTicks}"));
}
