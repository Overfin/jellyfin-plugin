using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Overfin.Jellyfin;

/// <summary>
/// A delivery as Overfin orders it: Jellyfin's IDs and closed values only.
/// Video null: no picture; Audio null: no audio.
/// </summary>
public sealed class DeliveryOrder
{
    public string ItemId { get; set; } = string.Empty;

    public string SourceId { get; set; } = string.Empty;

    /// <summary>"ts" (MPEG-TS) or "mp4" (fragmented MP4).</summary>
    public string Segments { get; set; } = string.Empty;

    /// <summary>Where the player starts: the segment Jellyfin makes first.</summary>
    public long StartTicks { get; set; }

    public DeliveryVideo? Video { get; set; }

    public DeliveryAudio? Audio { get; set; }
}

/// <summary>The picture: copied, or converted to a codec, a height, a bitrate, tone mapped or not.</summary>
public sealed class DeliveryVideo
{
    public bool Copy { get; set; }

    public string? Codec { get; set; }

    public int MaxHeight { get; set; }

    public int MaxBitrate { get; set; }

    /// <summary>An HDR picture mapped to SDR; false keeps HDR (a GPU path only).</summary>
    public bool ToneMap { get; set; }

    /// <summary>
    /// Whether the height was asked: false when only a bitrate was (a lower
    /// quality), so Jellyfin's own size for that bitrate is what was asked.
    /// Absent counts as asked (the strict check).
    /// </summary>
    public bool? HeightAsked { get; set; }
}

/// <summary>The audio stream, by Jellyfin's index: copied, or converted to a codec and channels.</summary>
public sealed class DeliveryAudio
{
    public int Index { get; set; } = -1;

    public bool Copy { get; set; }

    public string? Codec { get; set; }

    public int Channels { get; set; }
}

/// <summary>What the plugin answers: the delivery's ID, what Jellyfin made (closed values), and Jellyfin's media playlist.</summary>
public sealed record DeliveryAnswer(
    string Id,
    bool VideoCopied,
    string? VideoCodec,
    int Width,
    int Height,
    int VideoBitrate,
    bool ToneMapped,
    bool AudioCopied,
    string? AudioCodec,
    int AudioChannels,
    int AudioIndex,
    string Segments,
    string Playlist);

/// <summary>What this Jellyfin encodes now: registry tokens, and whether on a GPU, whether it tone maps.</summary>
public sealed record EncodersAnswer(List<string> Video, List<string> Audio, bool Hardware, bool ToneMapping);

/// <summary>A refusal: a closed code.</summary>
public sealed class DeliveryRefusedException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>A delivery as the plugin keeps it while it runs, in memory only.</summary>
internal sealed class Delivery
{
    public required string Id { get; init; }

    public required string DeviceId { get; init; }

    public required DeliveryOrder Order { get; init; }

    public required Source Source { get; init; }

    public DateTime LastSeen { get; set; } = DateTime.UtcNow;

    public long LastDownloadTicks { get; set; } = -1;

    /// <summary>The ffmpeg processes seen (a seek starts another), by identity.</summary>
    public HashSet<int> Seen { get; } = [];

    /// <summary>The output paths of its jobs, to delete what's left of them (never sent).</summary>
    public HashSet<string> Outputs { get; } = new(StringComparer.Ordinal);

    public bool Stopping { get; set; }
}

/// <summary>What a delivery reads of its version: its picture's and audio's facts.</summary>
/// <remarks>
/// Streams are the version's streams as Jellyfin numbers them, in its
/// order, and whether each is in another file (a subtitle file beside it).
/// </remarks>
internal sealed record Source(int? Width, int? Height, bool Hdr, int? AudioChannels, string? VideoCodec, string? AudioCodec, IReadOnlyList<(int Index, bool External)> Streams);

/// <summary>
/// Overfin's deliveries: Jellyfin's own HLS, started for an order's closed
/// values through a request to Jellyfin itself (on its own address, with
/// Overfin's key), its ffmpeg command line read as soon as it runs and
/// checked against the order, kept alive while Overfin pings it, and
/// stopped after two minutes without a segment read or a ping.
/// </summary>
public sealed class Deliveries : BackgroundService
{
    /// <summary>What a delivery's requests to Jellyfin say they are, and what Overfin's say too: Jellyfin names a transcode's files after it.</summary>
    public const string UserAgent = "Overfin";

    /// <summary>Seconds without a segment read or a ping before a delivery is stopped.</summary>
    public const int WatchdogSeconds = 120;

    /// <summary>The most deliveries at once.</summary>
    public const int MaxDeliveries = 32;

    /// <summary>The most a media playlist may weigh.</summary>
    private const int MaxPlaylist = 4 << 20;

    private static readonly HttpClient Client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private readonly ConcurrentDictionary<string, Delivery> _all = new(StringComparer.Ordinal);
    private readonly ILibraryManager _library;
    private readonly IMediaSourceManager _sources;
    private readonly ITranscodeManager _transcodes;
    private readonly IServerConfigurationManager _server;
    private readonly IMediaEncoder _encoder;
    private readonly ILogger<Deliveries> _log;

    public Deliveries(ILibraryManager library, IMediaSourceManager sources, ITranscodeManager transcodes, IServerConfigurationManager server, IMediaEncoder encoder, ILogger<Deliveries> log)
    {
        _library = library;
        _sources = sources;
        _transcodes = transcodes;
        _server = server;
        _encoder = encoder;
        _log = log;
    }

    private bool Hardware => _server.GetEncodingOptions().HardwareAccelerationType != HardwareAccelerationType.none;

    /// <summary>What this Jellyfin encodes now.</summary>
    public EncodersAnswer Encoders()
    {
        var video = new List<string>();
        foreach (var (token, encoder) in Made.VideoEncoders)
        {
            if (_encoder.SupportsEncoder(encoder))
            {
                video.Add(token);
            }
        }

        var audio = new List<string>();
        foreach (var (token, encoders) in Made.AudioEncoders)
        {
            if (encoders.Any(_encoder.SupportsEncoder))
            {
                audio.Add(token);
            }
        }

        var hardware = Hardware;
        // Jellyfin 12.2 tone maps on the GPU only with its setting on; on
        // the CPU it always does with tonemapx (IsSwTonemapAvailable reads
        // no setting), for a picture its own reading holds as HDR.
        var toneMapping = hardware ? _server.GetEncodingOptions().EnableTonemapping : _encoder.SupportsFilter("tonemapx");
        return new EncodersAnswer(video, audio, hardware, toneMapping);
    }

    /// <summary>
    /// Starts a delivery: Jellyfin's media playlist for the order, its first
    /// segment asked (ffmpeg starts there), Jellyfin's command line read and
    /// checked; a difference stops it and refuses. token is Overfin's key,
    /// as its request carried it: Jellyfin's own requests go with it.
    /// </summary>
    public async Task<DeliveryAnswer> StartAsync(DeliveryOrder o, string token, CancellationToken ct)
    {
        DeliveryRules.Validate(o);
        if (_all.Count >= MaxDeliveries)
        {
            throw new DeliveryRefusedException("busy");
        }

        var source = SourceOf(o);
        Precheck(o, source);
        var id = Guid.NewGuid().ToString("N");
        var d = new Delivery { Id = id, DeviceId = "overfin-delivery-" + id[..12], Order = o, Source = source };
        var root = Base() + "Videos/" + o.ItemId + "/";
        var query = DeliveryRules.Query(o, d, source);

        // Jellyfin's media playlist for these settings: its decisions run
        // here; nothing starts until a segment is asked.
        string playlist;
        using (var req = Request(root + "main.m3u8?" + query, token))
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            using var res = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new DeliveryRefusedException("jellyfin-" + ((int)res.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            playlist = await ReadSmall(res, MaxPlaylist, cts.Token).ConfigureAwait(false);
        }

        if (!playlist.StartsWith("#EXTM3U", StringComparison.Ordinal) || !playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
        {
            throw new DeliveryRefusedException("playlist-not-vod");
        }

        var segments = DeliveryRules.Segments(playlist);
        if (segments.Count == 0)
        {
            throw new DeliveryRefusedException("playlist-empty");
        }

        if (!_all.TryAdd(id, d))
        {
            throw new DeliveryRefusedException("busy");
        }

        // The segment the player starts at: ffmpeg starts there (and, in
        // fragmented MP4, writes the init segment too), so the player's own
        // first requests find their files and start nothing else.
        using var segmentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<bool>? warm = null;
        try
        {
            var first = DeliveryRules.FirstSegment(playlist, o.StartTicks, segments.Count);
            segmentCts.CancelAfter(TimeSpan.FromSeconds(90));
            warm = Warm(root + segments[first], token, segmentCts.Token);

            // Jellyfin's command line, read as soon as ffmpeg runs: often,
            // since a remux of a short file may be over (and Jellyfin let
            // go of its process) within a fraction of a second.
            Made? made = null;
            var until = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < until && made is null && !warm.IsCompleted)
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
                made = Capture(d).FirstOrDefault();
            }

            made ??= Capture(d).FirstOrDefault();

            if (made is null)
            {
                throw new DeliveryRefusedException("not-started");
            }

            var diff = made.Differences(o, source);
            if (diff.Count > 0)
            {
                throw new DeliveryRefusedException("made-differs:" + string.Join(',', diff));
            }

            if (!await warm.ConfigureAwait(false))
            {
                throw new DeliveryRefusedException("first-segment-failed");
            }

            var (width, height) = made.Size(source);
            var audioIndex = made.AudioStreamIndex is { } map ? DeliveryRules.JellyfinIndex(source.Streams, map) : -1;
            return new DeliveryAnswer(id, made.VideoCopied, made.VideoCodec, width, height, made.VideoBitrate ?? 0, made.ToneMapped,
                made.AudioCopied, made.AudioCodec, made.AudioChannels ?? 0, audioIndex, made.Segments ?? string.Empty, playlist);
        }
        catch
        {
            // A refusal: the first segment's request is cancelled and its end
            // awaited before the delivery stops, so it can't start a
            // transcode once the jobs are killed, which the watchdog would
            // never see. Its own failure doesn't hide the refusal's.
            if (warm is not null)
            {
                await segmentCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await warm.ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _log.LogDebug(e, "Overfin delivery {Id}: its first segment's request failed", id);
                }
            }

            await StopAsync(id).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A delivery's ping: Overfin's player is still there.</summary>
    public bool Ping(string id)
    {
        if (!_all.TryGetValue(id, out var d))
        {
            return false;
        }

        d.LastSeen = DateTime.UtcNow;
        if (_transcodes.GetTranscodingJob(id) is { HasExited: false })
        {
            _transcodes.PingTranscodingJob(id, false);
        }

        return true;
    }

    /// <summary>Stops a delivery: its ffmpeg, and its files deleted. False when there was none.</summary>
    public async Task<bool> StopAsync(string id)
    {
        if (!_all.TryRemove(id, out var d))
        {
            return false;
        }

        d.Stopping = true;
        Capture(d);
        try
        {
            await _transcodes.KillTranscodingJobs(d.DeviceId, d.Id, _ => true).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            _log.LogWarning("Overfin delivery {Id}: stopping its transcode failed", id);
        }

        DeleteOutputs(d);
        return true;
    }

    /// <summary>Stops every delivery (Overfin starting).</summary>
    public async Task<int> ClearAsync()
    {
        var n = 0;
        foreach (var id in _all.Keys.ToList())
        {
            if (await StopAsync(id).ConfigureAwait(false))
            {
                n++;
            }
        }

        return n;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tick = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // Each delivery on its own: a failure with one (a job,
            // Jellyfin's bookkeeping, a file) is logged and the others are
            // still checked; nothing escapes a background task, which could
            // stop Jellyfin, and the watchdog never dies silently.
            var watchdog = ++tick % 40 == 0;
            foreach (var d in _all.Values)
            {
                try
                {
                    await Check(d, watchdog).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.LogError(e, "Overfin delivery {Id}: checking it failed", d.Id);
                }
            }
        }
    }

    // Check compares each ffmpeg Jellyfin started for a delivery since last
    // looked (a seek starts another) against its order, as the first was;
    // with watchdog (every 10 seconds), its activity too.
    private async Task Check(Delivery d, bool watchdog)
    {
        foreach (var made in Capture(d))
        {
            var diff = made.Differences(d.Order, d.Source);
            if (diff.Count > 0)
            {
                _log.LogWarning("Overfin delivery {Id}: Jellyfin restarted it otherwise than ordered ({Differences}): stopped", d.Id, string.Join(',', diff));
                await StopAsync(d.Id).ConfigureAwait(false);
                return;
            }
        }

        if (!watchdog)
        {
            return;
        }

        // A segment read since counts as activity; two minutes without it
        // or a ping stop the delivery. A live one keeps Jellyfin's own kill
        // timer from ending it (a player paused, its buffer full, reads
        // nothing for a while).
        var job = _transcodes.GetTranscodingJob(d.Id);
        if (job is not null)
        {
            var pos = job.DownloadPositionTicks ?? -1;
            if (job.ActiveRequestCount > 0 || pos != d.LastDownloadTicks)
            {
                d.LastDownloadTicks = pos;
                d.LastSeen = DateTime.UtcNow;
            }
        }

        if ((DateTime.UtcNow - d.LastSeen).TotalSeconds >= WatchdogSeconds)
        {
            _log.LogInformation("Overfin delivery {Id}: no segment read nor ping for {Seconds} s, stopped", d.Id, WatchdogSeconds);
            await StopAsync(d.Id).ConfigureAwait(false);
        }
        else if (job is { HasExited: false })
        {
            _transcodes.PingTranscodingJob(d.Id, false);
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await ClearAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    // The ffmpeg processes Jellyfin started for a delivery since last
    // looked, as their command lines say.
    private List<Made> Capture(Delivery d)
    {
        var found = new List<Made>();
        var job = _transcodes.GetTranscodingJob(d.Id);
        if (job is null)
        {
            return found;
        }

        if (!string.IsNullOrEmpty(job.Path))
        {
            lock (d.Outputs)
            {
                d.Outputs.Add(job.Path);
            }
        }

        try
        {
            // Each process once, by the object itself: its ID is gone once
            // it ends, its command line isn't.
            if (job.Process is { } p && p.StartInfo.Arguments is { Length: > 0 } args)
            {
                lock (d.Seen)
                {
                    if (d.Seen.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(p)))
                    {
                        found.Add(Made.Parse(args));
                    }
                }
            }
        }
        catch (InvalidOperationException)
        {
            // The process ended meanwhile.
        }

        return found;
    }

    // What Jellyfin leaves of a delivery's jobs once they're killed: the
    // files named after their output, in Jellyfin's transcode folder only.
    private void DeleteOutputs(Delivery d)
    {
        string folder;
        try
        {
            folder = Path.GetFullPath(_server.GetTranscodePath());
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        {
            return;
        }

        List<string> outputs;
        lock (d.Outputs)
        {
            outputs = [.. d.Outputs];
        }

        foreach (var output in outputs)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(output));
            var stem = Path.GetFileNameWithoutExtension(output);
            if (!string.Equals(dir, folder.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal) || !Made.IsOutputStem(stem))
            {
                continue;
            }

            try
            {
                foreach (var f in Directory.EnumerateFiles(folder, stem + "*"))
                {
                    File.Delete(f);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("Overfin delivery {Id}: some of its transcode files couldn't be deleted", d.Id);
            }
        }
    }

    // The version: a film's or an episode's, from a file on disk.
    private Source SourceOf(DeliveryOrder o)
    {
        var item = _library.GetItemById(Guid.ParseExact(o.ItemId, "N"));
        if (item is not (MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Episode))
        {
            throw new DeliveryRefusedException("no-such-item");
        }

        var media = _sources.GetStaticMediaSources(item, false).FirstOrDefault(s => s.Id == o.SourceId);
        if (media is null || media.Protocol != MediaProtocol.File || media.IsRemote || string.IsNullOrEmpty(media.Path))
        {
            throw new DeliveryRefusedException("no-such-source");
        }

        var streams = media.MediaStreams ?? [];
        var video = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video && !s.IsExternal);
        MediaStream? audio = null;
        if (o.Audio is { } a)
        {
            audio = streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && !s.IsExternal && s.Index == a.Index)
                ?? throw new DeliveryRefusedException("no-such-audio");
        }

        if (o.Video is not null && video is null)
        {
            throw new DeliveryRefusedException("no-video");
        }

        return new Source(video?.Width, video?.Height, video?.VideoRange == VideoRange.HDR, audio?.Channels,
            video?.Codec?.ToLowerInvariant(), audio?.Codec?.ToLowerInvariant(), streams.Select(x => (x.Index, x.IsExternal)).ToList());
    }

    private void Precheck(DeliveryOrder o, Source s)
    {
        if (o.Video is { Copy: false } v)
        {
            if (!_encoder.SupportsEncoder(Made.VideoEncoders[v.Codec!]) && !Hardware)
            {
                throw new DeliveryRefusedException("no-encoder");
            }

            // On the CPU, Jellyfin always tone maps an HDR picture it
            // converts: keeping HDR needs a GPU path.
            if (s.Hdr && !v.ToneMap && !Hardware)
            {
                throw new DeliveryRefusedException("hdr-kept-needs-gpu");
            }

            if (s.Hdr && v.ToneMap && !Encoders().ToneMapping)
            {
                throw new DeliveryRefusedException("no-tone-mapping");
            }

            DeliveryRules.CheckRange(v, s);
        }

        if (o.Audio is { Copy: false } a && !Made.AudioEncoders[a.Codec!].Any(_encoder.SupportsEncoder))
        {
            throw new DeliveryRefusedException("no-encoder");
        }
    }

    // A request of Jellyfin to itself, with Overfin's key.
    private static HttpRequestMessage Request(string url, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Authorization", "MediaBrowser Token=\"" + token + "\"");
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue(UserAgent, null));
        return req;
    }

    // Asks a segment, read through and dropped; whether it came.
    private static async Task<bool> Warm(string url, string token, CancellationToken ct)
    {
        try
        {
            using var req = Request(url, token);
            using var res = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return false;
            }

            await using var body = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await body.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            return false;
        }
    }

    private static async Task<string> ReadSmall(HttpResponseMessage res, int max, CancellationToken ct)
    {
        await using var body = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + n > max)
            {
                throw new DeliveryRefusedException("playlist-too-large");
            }

            buffer.Write(chunk, 0, n);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    // Jellyfin's own address, as it listens on this machine.
    private string Base()
    {
        var net = _server.GetNetworkConfiguration();
        var prefix = string.IsNullOrEmpty(net.BaseUrl) ? string.Empty : "/" + net.BaseUrl.Trim('/');
        return $"http://127.0.0.1:{net.InternalHttpPort.ToString(CultureInfo.InvariantCulture)}{prefix}/";
    }
}

/// <summary>A delivery's rules that need nothing of Jellyfin: what an order may say, and the query it makes.</summary>
internal static class DeliveryRules
{
    /// <summary>The segments' length, in seconds.</summary>
    public const int SegmentSeconds = 6;

    internal static readonly string[] AllRanges =
        ["SDR", "HDR10", "HDR10Plus", "HLG", "DOVI", "DOVIWithHDR10", "DOVIWithHLG", "DOVIWithSDR", "DOVIWithHDR10Plus", "DOVIWithEL", "DOVIWithELHDR10Plus", "DOVIInvalid"];

    /// <summary>
    /// Tone mapping asked for a picture Jellyfin holds as SDR: Jellyfin
    /// decides from its own reading of the file (the stream's colour
    /// transfer), not from Overfin's, so it would only relabel the picture
    /// BT.709, never map it. Refused before ffmpeg starts.
    /// </summary>
    internal static void CheckRange(DeliveryVideo v, Source s)
    {
        if (v is { Copy: false, ToneMap: true } && !s.Hdr)
        {
            throw new DeliveryRefusedException("sdr-to-jellyfin");
        }
    }

    internal static void Validate(DeliveryOrder o)
    {
        if (!IsId(o.ItemId) || !IsId(o.SourceId) || o.Segments is not ("ts" or "mp4") || o.StartTicks < 0 || o.StartTicks > TimeSpan.FromDays(100).Ticks)
        {
            throw new DeliveryRefusedException("bad-order");
        }

        if (o.Video is { } v && !v.Copy && (v.Codec is null || !Made.VideoEncoders.ContainsKey(v.Codec) || v.MaxHeight is < 144 or > 4320 || v.MaxBitrate is < 100_000 or > 200_000_000))
        {
            throw new DeliveryRefusedException("bad-video");
        }

        if (o.Audio is { } a && (a.Index is < 0 or > 10_000 || (!a.Copy && (a.Codec is null || !Made.AudioEncoders.ContainsKey(a.Codec) || a.Channels is < 1 or > 8))))
        {
            throw new DeliveryRefusedException("bad-audio");
        }

        if (o.Video is null && o.Audio is null)
        {
            throw new DeliveryRefusedException("bad-order");
        }
    }

    private static bool IsId(string s) => s.Length == 32 && Guid.TryParseExact(s, "N", out var g) && g != Guid.Empty && s == g.ToString("N");

    // The query of Jellyfin's HLS for an order: closed values only.
    internal static string Query(DeliveryOrder o, Delivery d, Source s)
    {
        var q = new List<(string, string)>
        {
            ("MediaSourceId", o.SourceId),
            ("DeviceId", d.DeviceId),
            ("PlaySessionId", d.Id),
            ("SegmentContainer", o.Segments),
            ("SegmentLength", SegmentSeconds.ToString(CultureInfo.InvariantCulture)),
            ("MinSegments", "1"),
            ("SubtitleMethod", "Drop"),
            ("RequireAvc", "false"),
            ("EnableAutoStreamCopy", "true"),
        };
        if (o.Video is { } v)
        {
            if (v.Copy)
            {
                var codec = s.VideoCodec ?? "h264";
                q.Add(("VideoCodec", codec));
                q.Add(("AllowVideoStreamCopy", "true"));
                q.Add((codec + "-rangetype", string.Join(',', AllRanges)));
            }
            else
            {
                q.Add(("VideoCodec", v.Codec!));
                q.Add(("AllowVideoStreamCopy", "false"));
                var h = Math.Min(v.MaxHeight, s.Height ?? v.MaxHeight);
                q.Add(("MaxHeight", h.ToString(CultureInfo.InvariantCulture)));
                // Without a width, Jellyfin drops the height: the width this
                // height makes of the picture.
                if (s is { Width: > 0, Height: > 0 })
                {
                    var w = (int)Math.Round(h * (double)s.Width.Value / s.Height.Value / 2) * 2;
                    q.Add(("MaxWidth", w.ToString(CultureInfo.InvariantCulture)));
                }

                q.Add(("VideoBitrate", v.MaxBitrate.ToString(CultureInfo.InvariantCulture)));
                q.Add((v.Codec + "-rangetype", v.ToneMap ? "SDR" : "SDR,HDR10,HLG"));
            }
        }

        if (o.Audio is { } a)
        {
            q.Add(("AudioStreamIndex", a.Index.ToString(CultureInfo.InvariantCulture)));
            if (a.Copy)
            {
                q.Add(("AudioCodec", s.AudioCodec ?? "aac"));
                q.Add(("AllowAudioStreamCopy", "true"));
            }
            else
            {
                var ch = a.Channels.ToString(CultureInfo.InvariantCulture);
                q.Add(("AudioCodec", a.Codec!));
                q.Add(("AllowAudioStreamCopy", "false"));
                q.Add(("TranscodingMaxAudioChannels", ch));
                q.Add(("MaxAudioChannels", ch));
                q.Add(("AudioBitrate", (a.Channels > 2 ? 384_000 : 192_000).ToString(CultureInfo.InvariantCulture)));
            }
        }

        return string.Join('&', q.Select(p => p.Item1 + "=" + Uri.EscapeDataString(p.Item2)));
    }

    /// <summary>
    /// The segment of a media playlist that holds startTicks, by the
    /// playlist's own durations (#EXTINF). A stream that copies the picture
    /// is cut at its keyframes, so its segments aren't SegmentSeconds long
    /// (often 7 or 8 s): a segment picked as startTicks / SegmentSeconds
    /// lands minutes past the position, ffmpeg starts there, and Jellyfin
    /// starts it again when the player asks for its own. Without durations
    /// (a playlist of another form), that guess; always within count.
    /// </summary>
    internal static int FirstSegment(string playlist, long startTicks, int count)
    {
        var durations = new List<double>();
        double? pending = null;
        foreach (var line in playlist.Split('\n'))
        {
            var l = line.Trim();
            if (l.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var value = l["#EXTINF:".Length..].Split(',')[0];
                pending = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 && double.IsFinite(d) ? d : null;
            }
            else if (l.Length > 0 && !l.StartsWith('#'))
            {
                if (pending is not { } d)
                {
                    durations = null;
                    break;
                }

                durations.Add(d);
                pending = null;
            }
        }

        if (count <= 0)
        {
            return 0;
        }

        if (durations is null || durations.Count != count)
        {
            return (int)Math.Clamp(startTicks / TimeSpan.TicksPerSecond / SegmentSeconds, 0, count - 1);
        }

        var at = (double)startTicks / TimeSpan.TicksPerSecond;
        var start = 0.0;
        for (var i = 0; i < count; i++)
        {
            start += durations[i];
            if (at < start)
            {
                return i;
            }
        }

        return count - 1;
    }

    // The segments' URIs of a media playlist, in order (the init segment
    // aside).
    internal static List<string> Segments(string playlist)
    {
        var list = new List<string>();
        foreach (var line in playlist.Split('\n'))
        {
            var l = line.Trim();
            if (l.Length > 0 && !l.StartsWith('#'))
            {
                list.Add(l);
            }
        }

        return list;
    }

    /// <summary>
    /// Jellyfin's index of the stream ffmpeg maps as 0:map: the map-th
    /// stream of the file, as Jellyfin counts a file's own streams (those
    /// beside it, in other files, aside); -1 when there's none.
    /// </summary>
    internal static int JellyfinIndex(IReadOnlyList<(int Index, bool External)> streams, int map)
    {
        var own = streams.Where(s => !s.External).ToList();
        return map >= 0 && map < own.Count ? own[map].Index : -1;
    }

}
