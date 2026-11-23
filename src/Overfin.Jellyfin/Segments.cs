using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
/// Reads films' and episodes' media segments, by version, for the index
/// (in bulk, with the items), and notes in the change feed the items
/// whose segments changed when a task that makes them ends (Jellyfin's
/// segment scan, Intro Skipper's).
/// </summary>
public sealed class SegmentReader(ILibraryManager library, IMediaSourceManager sources, IMediaSegmentManager segments)
{
    /// <summary>The most segments a version keeps.</summary>
    public const int MaxPerVersion = 64;

    /// <summary>An item's segments, by version; null for an item of another kind.</summary>
    public List<IndexSegment>? Of(BaseItem item)
    {
        if (item is not (MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Episode))
        {
            return null;
        }

        var list = new List<IndexSegment>();
        foreach (var source in sources.GetStaticMediaSources(item, false))
        {
            // An alternate version is an item of its own, with its own segments.
            var owner = item;
            if (Guid.TryParseExact(source.Id, "N", out var id) && id != item.Id && library.GetItemById(id) is { } alternate)
            {
                owner = alternate;
            }

            var found = segments.GetSegmentsAsync(owner, null, library.GetLibraryOptions(owner)).GetAwaiter().GetResult();
            foreach (var s in found.Take(MaxPerVersion))
            {
                list.Add(new IndexSegment(source.Id, s.Type.ToString(), s.StartTicks, s.EndTicks));
            }
        }

        return list;
    }

}

/// <summary>
/// Notes items whose segments changed, once the tasks that make them end:
/// every film and episode is read again (in the background), and those
/// whose segments differ from the last read go into the change feed. The
/// first read, at start, only learns them (Overfin reads everything again
/// after Jellyfin starts anyway).
/// </summary>
public sealed class SegmentWatch(ILibraryManager library, SegmentReader reader, ChangeFeed feed, ITaskManager tasks, ILogger<SegmentWatch> log) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, string> _known = new();
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        tasks.TaskCompleted += Completed;
        try
        {
            // The first read, a while after Jellyfin starts.
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken).ConfigureAwait(false);
            Read(stoppingToken, note: false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await _wake.WaitAsync(stoppingToken).ConfigureAwait(false);
                Read(stoppingToken, note: true);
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

    private void Read(CancellationToken ct, bool note)
    {
        var ids = library.GetItemIds(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode], Recursive = true });
        var changed = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            if (library.GetItemById(id) is not { } item || reader.Of(item) is not { } list)
            {
                continue;
            }

            var digest = SegmentRules.Digest(list);
            var had = _known.TryGetValue(id, out var before);
            _known[id] = digest;
            if (note && (had ? before != digest : list.Count > 0))
            {
                feed.Note(id, false);
                changed++;
            }
        }

        if (changed > 0)
        {
            log.LogInformation("Overfin: media segments changed for {Count} items", changed);
        }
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
