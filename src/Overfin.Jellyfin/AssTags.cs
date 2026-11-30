using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Overfin.Jellyfin;

/// <summary>
/// ASS's override tags ({\i1}, {\an8}, \N…) turned into what WebVTT says
/// the same way, as Overfin's WebVTT keeps it (MSFP Media video 6.3):
/// italic and bold (&lt;i&gt;, &lt;b&gt;), a colour (WebVTT's eight, the
/// nearest), new lines, and where the cue sits (line, align). What WebVTT
/// can't say (fonts, sizes, \pos, karaoke, animations) goes; drawings
/// (shapes between \p1 and \p0) go with their text. They're found in ASS
/// and SSA tracks, and often in SRT files too.
/// </summary>
internal static partial class AssTags
{
    /// <summary>
    /// A cue's WebVTT text and settings (" line:0 align:left", or "") from
    /// a subtitle's text. raw: ASS's or SSA's text field, whose characters
    /// are all text (escaped here); otherwise SRT's or WebVTT's text, whose
    /// &lt;i&gt; and &lt;b&gt; stay, &lt;font color&gt; becomes a colour
    /// and &lt;u&gt; goes.
    /// </summary>
    public static (string Text, string Settings) ToWebVtt(string text, bool raw)
    {
        var state = new State();
        var at = 0;
        foreach (Match m in Block().Matches(text))
        {
            state.Plain(text[at..m.Index], raw);
            state.Override(m.Groups[1].Value);
            at = m.Index + m.Length;
        }

        state.Plain(text[at..], raw);
        return (state.Text(), Settings(state.Align));
    }

    // Where a cue sits, from ASS's numpad alignment (1 bottom left … 9 top
    // right; 2, bottom centre, is WebVTT's default).
    private static string Settings(int? align)
    {
        var parts = new List<string>();
        if (align is 7 or 8 or 9)
        {
            parts.Add("line:0");
        }
        else if (align is 4 or 5 or 6)
        {
            parts.Add("line:50%,center");
        }

        if (align is 1 or 4 or 7)
        {
            parts.Add("align:left");
        }
        else if (align is 3 or 6 or 9)
        {
            parts.Add("align:right");
        }

        return parts.Count == 0 ? string.Empty : " " + string.Join(' ', parts);
    }

    // WebVTT's colours, and the nearest of them to an ASS colour; white,
    // the usual one, is no colour at all.
    private static readonly (string Name, int R, int G, int B)[] Colours =
    [
        ("white", 255, 255, 255), ("lime", 0, 255, 0), ("cyan", 0, 255, 255), ("red", 255, 0, 0),
        ("yellow", 255, 255, 0), ("magenta", 255, 0, 255), ("blue", 0, 0, 255), ("black", 0, 0, 0),
    ];

    internal static string? Nearest(int r, int g, int b)
    {
        var best = Colours[0];
        var bestDistance = int.MaxValue;
        foreach (var c in Colours)
        {
            var d = ((c.R - r) * (c.R - r)) + ((c.G - g) * (c.G - g)) + ((c.B - b) * (c.B - b));
            if (d < bestDistance)
            {
                best = c;
                bestDistance = d;
            }
        }

        return best.Name == "white" ? null : best.Name;
    }

    // An ASS colour: &HBBGGRR& (blue first), with alpha before it or not.
    private static string? AssColour(string hex)
    {
        if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
        {
            return null;
        }

        return Nearest(v & 0xFF, (v >> 8) & 0xFF, (v >> 16) & 0xFF);
    }

    // An HTML colour (SRT's <font color>): #rrggbb, #rgb, or a few names.
    private static string? HtmlColour(string value)
    {
        var v = value.Trim().Trim('"', '\'').ToLowerInvariant();
        if (v.StartsWith('#'))
        {
            v = v[1..];
            if (v.Length == 3)
            {
                v = string.Concat(v[0], v[0], v[1], v[1], v[2], v[2]);
            }

            if (v.Length == 6 && int.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            {
                return Nearest((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
            }

            return null;
        }

        return v switch
        {
            "green" or "lime" => "lime",
            "aqua" or "cyan" => "cyan",
            "red" => "red",
            "yellow" => "yellow",
            "fuchsia" or "magenta" => "magenta",
            "blue" or "navy" => "blue",
            "black" => "black",
            _ => null,
        };
    }

    private sealed class State
    {
        private readonly List<StringBuilder> lines = [new()];
        private bool italic;
        private bool bold;
        private string? colour;
        private bool drawing;

        // The first alignment wins, as in ASS.
        public int? Align { get; private set; }

        public string Text() => string.Join('\n', lines);

        // Text between overrides, in the style they left.
        public void Plain(string text, bool raw)
        {
            if (drawing || text.Length == 0)
            {
                return;
            }

            text = text.Replace("\\N", "\n", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal)
                .Replace("\\h", " ", StringComparison.Ordinal);
            if (raw)
            {
                text = text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
                    .Replace(">", "&gt;", StringComparison.Ordinal);
            }
            else
            {
                text = Underline().Replace(text, string.Empty);
                text = FontEnd().Replace(text, "</c>");
                // Every <font> opens a colour, white when it names none, so its </font> closes one.
                text = Font().Replace(text, m => FontColour().Match(m.Groups[1].Value) is { Success: true } c && HtmlColour(c.Groups[1].Value) is { } name
                    ? $"<c.{name}>" : "<c.white>");
            }

            var first = true;
            foreach (var piece in text.Split('\n'))
            {
                if (!first)
                {
                    lines.Add(new StringBuilder());
                }

                first = false;
                if (piece.Length > 0)
                {
                    Run(lines[^1], piece);
                }
            }
        }

        // A run of text in the style it has, its tags closed at its end (so
        // every line is balanced).
        private void Run(StringBuilder line, string text)
        {
            if (colour != null)
            {
                line.Append("<c.").Append(colour).Append('>');
            }

            if (bold)
            {
                line.Append("<b>");
            }

            if (italic)
            {
                line.Append("<i>");
            }

            line.Append(text);
            if (italic)
            {
                line.Append("</i>");
            }

            if (bold)
            {
                line.Append("</b>");
            }

            if (colour != null)
            {
                line.Append("</c>");
            }
        }

        // An override block's tags, in order.
        public void Override(string block)
        {
            // Animations (\t(…)) hold tags for later: not followed.
            block = Animation().Replace(block, string.Empty);
            foreach (var tag in block.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                var t = tag.Trim();
                Match m;
                // A new line or a hard space written in braces ({\N}): text all the same.
                if (t is "N" or "n" or "h")
                {
                    Plain("\\" + t, raw: false);
                }
                else if ((m = Alignment().Match(t)).Success)
                {
                    Align ??= int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                }
                else if ((m = LegacyAlignment().Match(t)).Success)
                {
                    // SSA's \a: 1-3 bottom, 5-7 top, 9-11 middle (left, centre, right).
                    Align ??= int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) switch
                    {
                        1 => 1, 2 => 2, 3 => 3, 5 => 7, 6 => 8, 7 => 9, 9 => 4, 10 => 5, 11 => 6, _ => null,
                    };
                }
                else if ((m = Italic().Match(t)).Success)
                {
                    italic = m.Groups[1].Value == "1";
                }
                else if ((m = Bold().Match(t)).Success)
                {
                    bold = m.Groups[1].Value.Length > 0 && m.Groups[1].Value != "0";
                }
                else if ((m = Colour().Match(t)).Success)
                {
                    colour = m.Groups[1].Success ? AssColour(m.Groups[1].Value) : null;
                }
                else if (t.StartsWith('r'))
                {
                    italic = false;
                    bold = false;
                    colour = null;
                }
                else if ((m = Drawing().Match(t)).Success)
                {
                    drawing = m.Groups[1].Value.TrimStart('0').Length > 0;
                }
            }
        }
    }

    [GeneratedRegex(@"\{([^}]*)\}")]
    private static partial Regex Block();

    [GeneratedRegex(@"\\t\([^)]*\)")]
    private static partial Regex Animation();

    [GeneratedRegex(@"^an([1-9])$")]
    private static partial Regex Alignment();

    [GeneratedRegex(@"^a(\d{1,2})$")]
    private static partial Regex LegacyAlignment();

    [GeneratedRegex(@"^i([01]?)$")]
    private static partial Regex Italic();

    [GeneratedRegex(@"^b(\d*)$")]
    private static partial Regex Bold();

    [GeneratedRegex(@"^1?c(?:&H([0-9A-Fa-f]{1,8})&?)?$")]
    private static partial Regex Colour();

    [GeneratedRegex(@"^p(\d+)$")]
    private static partial Regex Drawing();

    [GeneratedRegex(@"</?u>", RegexOptions.IgnoreCase)]
    private static partial Regex Underline();

    [GeneratedRegex(@"<font\b([^>]*)>", RegexOptions.IgnoreCase)]
    private static partial Regex Font();

    [GeneratedRegex(@"color\s*=\s*(""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FontColour();

    [GeneratedRegex(@"</font>", RegexOptions.IgnoreCase)]
    private static partial Regex FontEnd();
}
