using System.Collections.Generic;
using System.Linq;
using Overfin.Jellyfin;
using Xunit;

namespace Overfin.Jellyfin.Tests;

public class DeliveriesTests
{
    // Jellyfin 12.2's command lines, as the delivery spike read them (the
    // file's path replaced).
    private const string H264At720 = "-analyzeduration 200M -probesize 1G  -i file:\"/media/x.mkv\" -map_metadata -1 -map_chapters -1 -threads 0 -map 0:0 -map 0:1 -map -0:s -codec:v:0 libx264 -preset veryfast -crf 23 -maxrate 3000000 -bufsize 6000000 -x264opts:0 subme=0:me_range=16:rc_lookahead=10:me=hex:open_gop=0 -force_key_frames:0 \"expr:gte(t,n_forced*6)\" -sc_threshold:v:0 0 -vf \"setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale=trunc(min(max(iw\\,ih*a)\\,min(1280\\,720*a))/2)*2:trunc(min(max(iw/a\\,ih)\\,min(1280/a\\,720))/2)*2,format=yuv420p\" -codec:a:0 libfdk_aac -ac 2 -ab 192000 -af \"volume=2\" -copyts -avoid_negative_ts disabled -max_muxing_queue_size 2048 -f hls -max_delay 5000000 -hls_time 6 -hls_segment_type mpegts -start_number 0 -hls_segment_filename \"/cache/transcodes/8ebc5657beaabe475197e57c855191b2%d.ts\" -hls_playlist_type vod -hls_list_size 0 -y \"/cache/transcodes/8ebc5657beaabe475197e57c855191b2.m3u8\"";

    private const string DvCopy = "-analyzeduration 200M -probesize 1G -fflags +genpts  -i file:\"/media/x.mkv\" -map_metadata -1 -map_chapters -1 -threads 0 -map 0:0 -map 0:1 -map -0:s -codec:v:0 copy -tag:v:0 hvc1 -strict -2 -bsf:v hevc_mp4toannexb -start_at_zero -codec:a:0 copy -copyts -avoid_negative_ts disabled -max_muxing_queue_size 2048 -f hls -max_delay 5000000 -hls_time 6 -hls_segment_type fmp4 -hls_fmp4_init_filename \"fc64eea8dbc7b5a7121231a64a85e08a-1.mp4\" -start_number 0 -hls_segment_filename \"/cache/transcodes/fc64eea8dbc7b5a7121231a64a85e08a%d.mp4\" -hls_playlist_type vod -hls_list_size 0 -y \"/cache/transcodes/fc64eea8dbc7b5a7121231a64a85e08a.m3u8\"";

    private const string WidthOnly = "-map 0:0 -map 0:1 -codec:v:0 libx264 -maxrate 1000000 -vf \"scale=trunc(min(max(iw\\,ih*a)\\,960)/2)*2:trunc(ow/a/2)*2,format=yuv420p\" -codec:a:0 libfdk_aac -ac 2 -hls_segment_type mpegts";

    private static Source Hd(bool hdr = false) => new(1920, 1080, hdr, 6, "h264", "eac3", [(0, false), (1, false), (2, false)]);

    [Fact]
    public void ReadsWhatWasMade()
    {
        var m = Made.Parse(H264At720);
        Assert.False(m.VideoCopied);
        Assert.Equal("h264", m.VideoCodec);
        Assert.Equal(3000000, m.VideoBitrate);
        Assert.Equal(720, m.ScaleHeight);
        Assert.Equal((1280, 720), m.Size(Hd()));
        Assert.False(m.ToneMapped);
        Assert.Equal("aac", m.AudioCodec);
        Assert.Equal(2, m.AudioChannels);
        Assert.Equal(1, m.AudioStreamIndex);
        Assert.Equal("ts", m.Segments);

        var dv = Made.Parse(DvCopy);
        Assert.True(dv.VideoCopied);
        Assert.True(dv.AudioCopied);
        Assert.Equal("mp4", dv.Segments);
        Assert.Null(dv.VideoCodec);

        var w = Made.Parse(WidthOnly);
        Assert.Equal((960, 540), w.Size(Hd()));
    }

    [Fact]
    public void ChecksWhatWasMade()
    {
        var order = new DeliveryOrder
        {
            ItemId = new string('1', 32), SourceId = new string('1', 32), Segments = "ts",
            Video = new DeliveryVideo { Codec = "h264", MaxHeight = 720, MaxBitrate = 3_000_000 },
            Audio = new DeliveryAudio { Index = 1, Codec = "aac", Channels = 2 },
        };
        Assert.Empty(Made.Parse(H264At720).Differences(order, Hd()));

        // Asked 1080p at 1 Mbps, Jellyfin made 540p: refused.
        order.Video.MaxHeight = 1080;
        order.Video.MaxBitrate = 1_000_000;
        Assert.Contains("height-cap", Made.Parse(WidthOnly).Differences(order, Hd()));

        // Only a bitrate asked (a lower quality): Jellyfin's own size is fine.
        order.Video.HeightAsked = false;
        Assert.DoesNotContain("height-cap", Made.Parse(WidthOnly).Differences(order, Hd()));
        order.Video.HeightAsked = null;

        // A bitrate lower than asked is fine; higher is not.
        order.Video.MaxHeight = 720;
        order.Video.MaxBitrate = 8_000_000;
        Assert.Empty(Made.Parse(H264At720).Differences(order, Hd()));
        order.Video.MaxBitrate = 2_000_000;
        Assert.Contains("bitrate-over", Made.Parse(H264At720).Differences(order, Hd()));
        order.Video.MaxBitrate = 3_000_000;

        // An HDR picture made SDR when asked to keep it, and the other way.
        Assert.Contains("not-tone-mapped", Made.Parse(H264At720).Differences(new DeliveryOrder
        {
            Segments = "ts", Video = new DeliveryVideo { Codec = "h264", MaxHeight = 720, MaxBitrate = 3_000_000, ToneMap = true },
            Audio = order.Audio,
        }, Hd(hdr: true)));

        // Tone mapping asked of a picture Jellyfin holds as SDR: refused
        // before ffmpeg starts, and never taken as done; Jellyfin 12.2's
        // tonemapx on the CPU is.
        var toneMap = new DeliveryVideo { Codec = "h264", MaxHeight = 720, MaxBitrate = 3_000_000, ToneMap = true };
        Assert.Equal("sdr-to-jellyfin", Assert.Throws<DeliveryRefusedException>(() => DeliveryRules.CheckRange(toneMap, Hd())).Message);
        DeliveryRules.CheckRange(toneMap, Hd(hdr: true));
        DeliveryRules.CheckRange(new DeliveryVideo { Copy = true }, Hd());
        var mapped = new DeliveryOrder { Segments = "ts", Video = toneMap, Audio = order.Audio };
        Assert.Contains("not-tone-mapped", Made.Parse(H264At720).Differences(mapped, Hd()));
        Assert.Empty(Made.Parse(H264At720.Replace("setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,", "setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc,", System.StringComparison.Ordinal)
            .Replace(",format=yuv420p", ",tonemapx=tonemap=bt2390:desat=0:peak=100:t=bt709:m=bt709:p=bt709:format=yuv420p", System.StringComparison.Ordinal)).Differences(mapped, Hd(hdr: true)));

        // Another audio stream, more channels, other segments, the video copied.
        order.Audio.Index = 2;
        Assert.Contains("audio-stream", Made.Parse(H264At720).Differences(order, Hd()));
        order.Audio.Index = 1;
        order.Audio.Channels = 1;
        Assert.Contains("audio-channels", Made.Parse(H264At720).Differences(order, Hd()));
        order.Audio.Channels = 2;
        order.Segments = "mp4";
        Assert.Contains("segments", Made.Parse(H264At720).Differences(order, Hd()));
        Assert.Contains("video-copied", Made.Parse(DvCopy).Differences(order, Hd()));
    }

    [Fact]
    public void NumbersStreamsAsJellyfinDoes()
    {
        // A subtitle file beside the video is numbered first by Jellyfin;
        // ffmpeg counts the file's own streams only.
        var streams = new List<(int, bool)> { (0, true), (1, false), (2, false), (3, false) };
        Assert.Equal(1, DeliveryRules.JellyfinIndex(streams, 0));
        Assert.Equal(3, DeliveryRules.JellyfinIndex(streams, 2));
        Assert.Equal(-1, DeliveryRules.JellyfinIndex(streams, 3));
    }

    [Fact]
    public void QueryHasClosedValuesOnly()
    {
        var o = new DeliveryOrder
        {
            ItemId = new string('a', 32), SourceId = new string('b', 32), Segments = "mp4",
            Video = new DeliveryVideo { Codec = "hevc", MaxHeight = 720, MaxBitrate = 3_000_000, ToneMap = true },
            Audio = new DeliveryAudio { Index = 1, Copy = true },
        };
        var d = new Delivery { Id = new string('c', 32), DeviceId = "overfin-delivery-cccccccccccc", Order = o, Source = Hd() };
        var q = DeliveryRules.Query(o, d, Hd()).Split('&').ToDictionary(p => p.Split('=')[0], p => System.Uri.UnescapeDataString(p.Split('=')[1]));
        Assert.Equal(new string('b', 32), q["MediaSourceId"]);
        Assert.Equal(new string('c', 32), q["PlaySessionId"]);
        Assert.Equal("720", q["MaxHeight"]);
        Assert.Equal("1280", q["MaxWidth"]);
        Assert.Equal("SDR", q["hevc-rangetype"]);
        Assert.Equal("eac3", q["AudioCodec"]);
        Assert.Equal("true", q["AllowAudioStreamCopy"]);
        Assert.False(q.ContainsKey("ApiKey"));
        Assert.False(q.ContainsKey("api_key"));
    }

    // The query's other cases: a picture copied (its codec Jellyfin's,
    // every range type taken), the audio converted (its channels, a
    // bitrate for its channels), the height capped at the file's, no
    // width when the file's size isn't known, HDR kept when not tone
    // mapped; without audio, no audio member.
    [Fact]
    public void QueryForEachKindOfOrder()
    {
        static Dictionary<string, string> Q(DeliveryOrder o, Source s) =>
            DeliveryRules.Query(o, new Delivery { Id = new string('c', 32), DeviceId = "d", Order = o, Source = s }, s)
                .Split('&').ToDictionary(p => p.Split('=')[0], p => System.Uri.UnescapeDataString(p.Split('=')[1]));
        var ids = (Item: new string('a', 32), Source: new string('b', 32));

        var copy = Q(new DeliveryOrder { ItemId = ids.Item, SourceId = ids.Source, Segments = "ts", Video = new DeliveryVideo { Copy = true },
            Audio = new DeliveryAudio { Index = 2, Codec = "aac", Channels = 6 } }, Hd(hdr: true));
        Assert.Equal("h264", copy["VideoCodec"]);
        Assert.Equal("true", copy["AllowVideoStreamCopy"]);
        Assert.Equal(string.Join(',', DeliveryRules.AllRanges), copy["h264-rangetype"]);
        Assert.False(copy.ContainsKey("MaxHeight"));
        Assert.Equal("2", copy["AudioStreamIndex"]);
        Assert.Equal("aac", copy["AudioCodec"]);
        Assert.Equal("false", copy["AllowAudioStreamCopy"]);
        Assert.Equal("6", copy["TranscodingMaxAudioChannels"]);
        Assert.Equal("6", copy["MaxAudioChannels"]);
        Assert.Equal("384000", copy["AudioBitrate"]);

        var stereo = Q(new DeliveryOrder { ItemId = ids.Item, SourceId = ids.Source, Segments = "ts",
            Audio = new DeliveryAudio { Index = 1, Codec = "aac", Channels = 2 } }, Hd());
        Assert.Equal("192000", stereo["AudioBitrate"]);
        Assert.False(stereo.ContainsKey("VideoCodec"));

        // 2160p asked of a 1080p file: 1080p, its width with it.
        var capped = Q(new DeliveryOrder { ItemId = ids.Item, SourceId = ids.Source, Segments = "mp4",
            Video = new DeliveryVideo { Codec = "h264", MaxHeight = 2160, MaxBitrate = 20_000_000 } }, Hd(hdr: true));
        Assert.Equal("1080", capped["MaxHeight"]);
        Assert.Equal("1920", capped["MaxWidth"]);
        Assert.Equal("SDR,HDR10,HLG", capped["h264-rangetype"]);
        Assert.False(capped.ContainsKey("AudioStreamIndex"));

        // A file whose size Jellyfin doesn't know: the height asked, no width.
        var unknown = Q(new DeliveryOrder { ItemId = ids.Item, SourceId = ids.Source, Segments = "ts",
            Video = new DeliveryVideo { Codec = "h264", MaxHeight = 720, MaxBitrate = 3_000_000 } }, new Source(null, null, false, null, null, null, []));
        Assert.Equal("720", unknown["MaxHeight"]);
        Assert.False(unknown.ContainsKey("MaxWidth"));

        // Copied with codecs Jellyfin didn't read: h264 and aac.
        var blind = Q(new DeliveryOrder { ItemId = ids.Item, SourceId = ids.Source, Segments = "ts", Video = new DeliveryVideo { Copy = true },
            Audio = new DeliveryAudio { Index = 1, Copy = true } }, new Source(null, null, false, null, null, null, []));
        Assert.Equal("h264", blind["VideoCodec"]);
        Assert.Equal("aac", blind["AudioCodec"]);
    }

    [Fact]
    public void RefusesMalformedOrders()
    {
        var good = new DeliveryOrder { ItemId = new string('a', 32), SourceId = new string('b', 32), Segments = "ts", Video = new DeliveryVideo { Copy = true } };
        DeliveryRules.Validate(good);
        foreach (var bad in new[]
        {
            new DeliveryOrder { ItemId = "../x", SourceId = new string('b', 32), Segments = "ts", Video = new DeliveryVideo { Copy = true } },
            new DeliveryOrder { ItemId = new string('A', 32), SourceId = new string('b', 32), Segments = "ts", Video = new DeliveryVideo { Copy = true } },
            new DeliveryOrder { ItemId = new string('a', 32), SourceId = new string('b', 32), Segments = "m3u8", Video = new DeliveryVideo { Copy = true } },
            new DeliveryOrder { ItemId = new string('a', 32), SourceId = new string('b', 32), Segments = "ts", Video = new DeliveryVideo { Codec = "-vf evil", MaxHeight = 720, MaxBitrate = 1_000_000 } },
            new DeliveryOrder { ItemId = new string('a', 32), SourceId = new string('b', 32), Segments = "ts", Video = new DeliveryVideo { Codec = "h264", MaxHeight = 99999, MaxBitrate = 1_000_000 } },
            new DeliveryOrder { ItemId = new string('a', 32), SourceId = new string('b', 32), Segments = "ts", Audio = new DeliveryAudio { Index = 1, Codec = "aac", Channels = 99 } },
            new DeliveryOrder { ItemId = new string('a', 32), SourceId = new string('b', 32), Segments = "ts" },
            new DeliveryOrder { ItemId = new string('a', 32), SourceId = new string('b', 32), Segments = "ts", StartTicks = -1, Video = new DeliveryVideo { Copy = true } },
        })
        {
            Assert.Throws<DeliveryRefusedException>(() => DeliveryRules.Validate(bad));
        }
    }

    // The first segment by the playlist's own durations: a stream that
    // copies the picture is cut at its keyframes, not every 6 seconds
    // (2026-11-29: at 01:07:30 of a 4K film, the guess by 6 s was segment
    // 676, which starts at 01:19:28; the player's own was 576).
    [Fact]
    public void FirstSegmentByDurations()
    {
        var b = new System.Text.StringBuilder("#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-MAP:URI=\"hls1/main/-1.mp4\"\n");
        for (var i = 0; i < 1000; i++)
        {
            b.Append(System.Globalization.CultureInfo.InvariantCulture, $"#EXTINF:{(i % 2 == 0 ? 6.006 : 8.008)}, nodesc\nhls1/main/{i}.mp4?runtimeTicks={i}\n");
        }

        b.Append("#EXT-X-ENDLIST\n");
        var p = b.ToString();
        Assert.Equal(0, DeliveryRules.FirstSegment(p, 0, 1000));
        Assert.Equal(0, DeliveryRules.FirstSegment(p, System.TimeSpan.FromSeconds(6).Ticks, 1000));
        Assert.Equal(1, DeliveryRules.FirstSegment(p, System.TimeSpan.FromSeconds(6.1).Ticks, 1000));
        Assert.Equal(2, DeliveryRules.FirstSegment(p, System.TimeSpan.FromSeconds(14.1).Ticks, 1000));
        // About 01:07:30 (4050.1 s): 289 pairs of 14.014 s end at 4050.046 s,
        // where segment 578 starts; by 6 s it would have been 675.
        Assert.Equal(578, DeliveryRules.FirstSegment(p, System.TimeSpan.FromSeconds(4050.1).Ticks, 1000));
        Assert.Equal(999, DeliveryRules.FirstSegment(p, System.TimeSpan.FromDays(1).Ticks, 1000));
        // Without durations, the guess by 6 s, within the list.
        Assert.Equal(2, DeliveryRules.FirstSegment("#EXTM3U\na.mp4\nb.mp4\nc.mp4\n", System.TimeSpan.FromSeconds(13).Ticks, 3));
        Assert.Equal(2, DeliveryRules.FirstSegment("#EXTM3U\na.mp4\nb.mp4\nc.mp4\n", System.TimeSpan.FromHours(1).Ticks, 3));
    }

    [Fact]
    public void SegmentsOfAPlaylist()
    {
        var p = "#EXTM3U\n#EXT-X-MAP:URI=\"hls1/main/-1.mp4?a=b\"\n#EXTINF:6.0, nodesc\nhls1/main/0.mp4?a=b\n#EXTINF:6.0, nodesc\nhls1/main/1.mp4?a=b\n#EXT-X-ENDLIST\n";
        Assert.Equal(new List<string> { "hls1/main/0.mp4?a=b", "hls1/main/1.mp4?a=b" }, DeliveryRules.Segments(p));
        Assert.True(Made.IsOutputStem("fc64eea8dbc7b5a7121231a64a85e08a"));
        Assert.False(Made.IsOutputStem("../etc"));
    }

    [Fact]
    public void TasksThatMakeSegments()
    {
        Assert.True(SegmentRules.MakesSegments("TaskExtractMediaSegments", "Media Segment Scan"));
        Assert.True(SegmentRules.MakesSegments("CPBIntroSkipperDetectIntroductions", "Detect Intros"));
        Assert.False(SegmentRules.MakesSegments("DeleteTranscodeFiles", "Clean Transcode Directory"));
        var a = new List<IndexSegment> { new("s", "Intro", 0, 10), new("s", "Outro", 90, 100) };
        Assert.Equal(SegmentRules.Digest(a), SegmentRules.Digest(Enumerable.Reverse(a)));
        Assert.NotEqual(SegmentRules.Digest(a), SegmentRules.Digest(a.Take(1)));
    }
}
