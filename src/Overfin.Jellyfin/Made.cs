using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Overfin.Jellyfin;

/// <summary>
/// What a Jellyfin ffmpeg command line says it makes: read, never changed
/// or run by the plugin (the arguments are Jellyfin's own).
/// </summary>
internal sealed partial class Made
{
    /// <summary>The video codecs Overfin may order, and Jellyfin's software encoder of each.</summary>
    public static readonly Dictionary<string, string> VideoEncoders = new(StringComparer.Ordinal)
    {
        ["h264"] = "libx264",
        ["hevc"] = "libx265",
        ["av1"] = "libsvtav1",
    };

    /// <summary>The audio codecs Overfin may order, and Jellyfin's encoders of each.</summary>
    public static readonly Dictionary<string, string[]> AudioEncoders = new(StringComparer.Ordinal)
    {
        ["aac"] = ["libfdk_aac", "aac"],
        ["ac3"] = ["ac3"],
        ["eac3"] = ["eac3"],
        ["mp3"] = ["libmp3lame"],
        ["opus"] = ["libopus"],
        ["flac"] = ["flac"],
    };

    public bool VideoCopied { get; init; }

    /// <summary>The codec converted to (a token); null when copied or unknown.</summary>
    public string? VideoCodec { get; init; }

    public int? VideoBitrate { get; init; }

    /// <summary>The height the scale filter caps the picture at; null when not read.</summary>
    public int? ScaleHeight { get; init; }

    /// <summary>A cap of the width alone (Jellyfin dropped the height).</summary>
    public int? ScaleWidthOnly { get; init; }

    public bool ToneMapped { get; init; }

    public bool AudioCopied { get; init; }

    public string? AudioCodec { get; init; }

    public int? AudioChannels { get; init; }

    /// <summary>The audio stream's map in the file (0:n), as ffmpeg counts the file's streams.</summary>
    public int? AudioStreamIndex { get; init; }

    /// <summary>"ts" or "mp4".</summary>
    public string? Segments { get; init; }

    [GeneratedRegex(@"-codec:v:0 (\S+)")]
    private static partial Regex VCodec();

    [GeneratedRegex(@"-codec:a:0 (\S+)")]
    private static partial Regex ACodec();

    [GeneratedRegex(@"(?:-maxrate|-b:v) (\d{1,10})\b")]
    private static partial Regex VBitrate();

    [GeneratedRegex(@" -ac (\d{1,2})\b")]
    private static partial Regex AChannels();

    [GeneratedRegex(@"-map 0:(\d{1,5})\b")]
    private static partial Regex Maps();

    [GeneratedRegex(@"-hls_segment_type (\S+)")]
    private static partial Regex SegType();

    // The software scale filter's caps: min(W\,H*a) and min(W/a\,H).
    [GeneratedRegex(@"min\(\d+/a\\,(\d+)\)")]
    private static partial Regex ScaleH();

    [GeneratedRegex(@"scale=trunc\(min\(max\(iw\\,ih\*a\)\\,(\d+)\)/\d+\)\*\d+:trunc\(ow/a/2\)\*2")]
    private static partial Regex ScaleWOnly();

    [GeneratedRegex(@"^[0-9a-f]{32}$")]
    private static partial Regex Stem();

    /// <summary>Whether a name is one of Jellyfin's transcode outputs' (32 hex digits).</summary>
    public static bool IsOutputStem(string name) => Stem().IsMatch(name);

    private static int? Number(Match m) =>
        m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>Reads a command line.</summary>
    public static Made Parse(string args)
    {
        var v = VCodec().Match(args).Groups[1].Value;
        var a = ACodec().Match(args).Groups[1].Value;
        var maps = Maps().Matches(args).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
        var seg = SegType().Match(args).Groups[1].Value;
        return new Made
        {
            VideoCopied = v == "copy",
            VideoCodec = v == "copy" ? null : VideoToken(v),
            VideoBitrate = Number(VBitrate().Match(args)),
            ScaleHeight = Number(ScaleH().Match(args)),
            ScaleWidthOnly = Number(ScaleWOnly().Match(args)),
            ToneMapped = args.Contains("tonemap", StringComparison.Ordinal),
            AudioCopied = a == "copy",
            AudioCodec = a == "copy" ? null : AudioToken(a),
            AudioChannels = Number(AChannels().Match(args)),
            AudioStreamIndex = maps.Count > 1 ? maps[1] : null,
            Segments = seg switch { "mpegts" => "ts", "fmp4" => "mp4", _ => null },
        };
    }

    // An encoder's codec, as a token: Jellyfin's software encoder, or a
    // hardware one named after the codec (h264_vaapi, hevc_qsv…).
    private static string? VideoToken(string encoder)
    {
        foreach (var (token, sw) in VideoEncoders)
        {
            if (encoder == sw || encoder.StartsWith(token + "_", StringComparison.Ordinal))
            {
                return token;
            }
        }

        return encoder == "libaom-av1" ? "av1" : null;
    }

    private static string? AudioToken(string encoder)
    {
        foreach (var (token, encoders) in AudioEncoders)
        {
            if (encoders.Contains(encoder))
            {
                return token;
            }
        }

        return null;
    }

    /// <summary>The size made of a converted picture: the height its scale caps it at, the width its shape gives (even numbers, as Jellyfin's filter rounds them); zeros when copied or not read.</summary>
    public (int Width, int Height) Size(Source s)
    {
        if (VideoCopied || s is not { Width: > 0, Height: > 0 })
        {
            return (0, 0);
        }

        var aspect = (double)s.Width!.Value / s.Height!.Value;
        int h;
        if (ScaleHeight is { } sh)
        {
            h = Math.Min(sh, s.Height.Value);
        }
        else if (ScaleWidthOnly is { } wo)
        {
            h = (int)(Math.Min(wo, s.Width.Value) / aspect);
        }
        else
        {
            return (0, 0);
        }

        h = h / 2 * 2;
        var w = (int)(h * aspect / 2) * 2;
        return (w, h);
    }

    /// <summary>
    /// What was made otherwise than ordered, as closed codes; a bitrate at
    /// or below the one asked is fine (Jellyfin caps it near the source's).
    /// </summary>
    public List<string> Differences(DeliveryOrder o, Source s)
    {
        var d = new List<string>();
        if (o.Video is { } v)
        {
            if (v.Copy != VideoCopied)
            {
                d.Add(v.Copy ? "video-converted" : "video-copied");
            }
            else if (!v.Copy)
            {
                if (VideoCodec != v.Codec)
                {
                    d.Add("video-codec");
                }

                var want = Math.Min(v.MaxHeight, s.Height ?? v.MaxHeight);
                var (_, h) = Size(s);
                if (v.HeightAsked != false && h > 0 && h < want - 2)
                {
                    d.Add("height-cap");
                }
                else if (h > want)
                {
                    d.Add("height-over");
                }

                if (VideoBitrate is { } b && b > v.MaxBitrate)
                {
                    d.Add("bitrate-over");
                }

                if ((s.Hdr || v.ToneMap) && v.ToneMap != ToneMapped)
                {
                    d.Add(ToneMapped ? "tone-mapped" : "not-tone-mapped");
                }
            }
        }

        if (o.Audio is { } a)
        {
            var map = AudioStreamIndex is { } m ? DeliveryRules.JellyfinIndex(s.Streams, m) : -1;
            if (map != a.Index)
            {
                d.Add("audio-stream");
            }
            else if (a.Copy != AudioCopied)
            {
                d.Add(a.Copy ? "audio-converted" : "audio-copied");
            }
            else if (!a.Copy && AudioCodec != a.Codec)
            {
                d.Add("audio-codec");
            }
            else if (!a.Copy && AudioChannels is { } ch && ch > a.Channels)
            {
                d.Add("audio-channels");
            }
        }

        if (Segments != o.Segments)
        {
            d.Add("segments");
        }

        return d;
    }
}
