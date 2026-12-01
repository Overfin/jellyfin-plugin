using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Overfin.Jellyfin;

/// <summary>The plugin's version and Jellyfin's, for Overfin to check at start.</summary>
public record InfoAnswer(string Plugin, string Jellyfin);

/// <summary>
/// The library's changes since a number: Reset when the reader must read
/// everything again first (from Generation and Last).
/// </summary>
public record ChangesAnswer(string Generation, long Last, bool Reset, List<Change> Changes);

/// <summary>The plugin's routes, for Overfin alone.</summary>
[ApiController]
[Route("Overfin")]
[AllowAnonymous] // OverfinOnly decides, first: a 404 to anyone else
[OverfinOnly]
public class OverfinController : ControllerBase
{
    private readonly IServerApplicationHost _host;
    private readonly ILibraryManager _library;
    private readonly IMediaSourceManager _sources;
    private readonly IMediaEncoder _encoder;
    private readonly ChangeFeed _feed;
    private readonly SegmentReader _segments;
    private readonly ILogger<OverfinController> _log;

    public OverfinController(IServerApplicationHost host, ILibraryManager library, IMediaSourceManager sources, IMediaEncoder encoder, ChangeFeed feed, SegmentReader segments, ILogger<OverfinController> log)
    {
        _log = log;
        _segments = segments;
        _host = host;
        _library = library;
        _sources = sources;
        _encoder = encoder;
        _feed = feed;
    }

    /// <summary>The most items one page of the index may hold.</summary>
    private const int MaxPage = 2000;

    /// <summary>
    /// GET /Overfin/Items?after=&amp;limit= : the films, series, seasons and
    /// episodes of every library, as Overfin's index keeps them, by ID, after
    /// `after`; or, with ids (at most 200, comma-separated), those of them
    /// still in a library. Never a path (IndexItem). Films and episodes read
    /// by ID come with their media segments, by version; a page by `after`
    /// leaves them out (GET /Overfin/Segments).
    /// </summary>
    [HttpGet("Items")]
    public ActionResult<IndexPage> Items([FromQuery] string? after, [FromQuery] int limit = 500, [FromQuery] string? ids = null)
    {
        if (ids is not null)
        {
            var list = new List<Guid>();
            foreach (var s in ids.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (list.Count == 200 || !Guid.TryParseExact(s, "N", out var id))
                {
                    return NotFound();
                }

                if (id != Guid.Empty)
                {
                    list.Add(id);
                }
            }

            return new IndexPage(IndexItems.ByIds(_library, list, x => _segments.Of(x)), null);
        }

        if (limit < 1 || limit > MaxPage || (after is not null && !Guid.TryParseExact(after, "N", out _)))
        {
            return NotFound();
        }

        return IndexItems.Page(_library, after?.ToLowerInvariant(), limit, m => _log.LogInformation("{Times}", m));
    }

    /// <summary>
    /// GET /Overfin/Segments?after=&amp;limit= : every film's and episode's
    /// media segments (skip markers), by version, by ID after `after`, at
    /// most `limit` items, those with none included. Read apart from the
    /// index's pages, which leave them out.
    /// </summary>
    [HttpGet("Segments")]
    public ActionResult<SegmentsPage> Segments([FromQuery] string? after, [FromQuery] int limit = 500)
    {
        if (limit < 1 || limit > MaxPage || (after is not null && !Guid.TryParseExact(after, "N", out _)))
        {
            return NotFound();
        }

        return _segments.Page(after?.ToLowerInvariant(), limit, m => _log.LogInformation("{Times}", m));
    }

    /// <summary>
    /// GET /Overfin/Changes?generation=&amp;since=&amp;limit= : the items changed
    /// after `since` in this generation of the feed (Jellyfin's start), at
    /// most `limit` (5000); Reset, with the current generation and number,
    /// when the reader must read the library again first.
    /// </summary>
    [HttpGet("Changes")]
    public ActionResult<ChangesAnswer> Changes([FromQuery] string? generation, [FromQuery] long since = 0, [FromQuery] int limit = 1000)
    {
        if (limit < 1 || limit > 5000)
        {
            return NotFound();
        }

        // The number first: changes noted while the reader reads everything
        // again come after it.
        var last = _feed.Last;
        if (generation is null || _feed.Since(generation, since, limit) is not { } got)
        {
            return new ChangesAnswer(_feed.Generation, last, true, []);
        }

        return new ChangesAnswer(_feed.Generation, got.Last, false, got.Changes);
    }

    /// <summary>GET /Overfin/Info: which plugin and which Jellyfin answer.</summary>
    [HttpGet("Info")]
    public ActionResult<InfoAnswer> Info() =>
        new InfoAnswer(typeof(Plugin).Assembly.GetName().Version?.ToString(3) ?? "", _host.ApplicationVersionString);

    /// <summary>The most a frame may weigh, as a JPEG.</summary>
    private const int MaxFrame = 10 << 20;

    /// <summary>
    /// GET /Overfin/Frame/{item}/{source}?at=: one frame of that version at
    /// that moment (seconds), as a JPEG at most 1920 pixels wide, HDR mapped
    /// to standard range. Only files on disk: a stream from the network is a
    /// 404, never fetched.
    /// </summary>
    [HttpGet("Frame/{item:guid}/{source}")]
    public async Task<IActionResult> Frame(Guid item, string source, [FromQuery] double at, CancellationToken cancel)
    {
        if (!Jellyfin.Frame.Valid(at))
        {
            return NotFound();
        }

        var video = _library.GetItemById(item);
        var media = video is null ? null : _sources.GetStaticMediaSources(video, false).FirstOrDefault(s => s.Id == source);
        var stream = media?.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Video && !s.IsExternal);
        if (media is null || stream is null || media.Protocol != MediaProtocol.File || string.IsNullOrEmpty(media.Path))
        {
            return NotFound();
        }

        // Past the end, when the length is known: no frame there (ffmpeg
        // would fail, which reads as a failure, not "nothing at that moment").
        if (media.RunTimeTicks is > 0 && at >= TimeSpan.FromTicks(media.RunTimeTicks.Value).TotalSeconds)
        {
            return NotFound();
        }

        var hdr = stream.VideoRange == VideoRange.HDR;
        var (output, failure) = await Ffmpeg.Run(_encoder.EncoderPath, Jellyfin.Frame.Arguments(media.Path, at, hdr), MaxFrame, cancel).ConfigureAwait(false);
        if (failure != RunFailure.None)
        {
            return StatusCode(failure == RunFailure.TooSlow ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway);
        }

        // A moment past the end gives no frame.
        return output.Length == 0 ? NotFound() : File(output, "image/jpeg");
    }
}
