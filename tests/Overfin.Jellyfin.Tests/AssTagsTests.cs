using Xunit;

namespace Overfin.Jellyfin.Tests;

public class AssTagsTests
{
    private static (string, string) Ass(string text) => AssTags.ToWebVtt(text, raw: true);

    private static (string, string) Srt(string text) => AssTags.ToWebVtt(text, raw: false);

    [Fact]
    public void NewLinesAndSpaces()
    {
        Assert.Equal(("Hello\nworld here", string.Empty), Ass(@"Hello\Nworld\hhere"));
        Assert.Equal(("a\nb", string.Empty), Ass(@"a\nb"));
        Assert.Equal(("one\ntwo", string.Empty), Srt(@"one{\N}two"));
    }

    [Fact]
    public void Styles()
    {
        Assert.Equal(("<i>Hello</i> world", string.Empty), Ass(@"{\i1}Hello{\i0} world"));
        Assert.Equal(("<b>Loud</b>", string.Empty), Ass(@"{\b1}Loud"));
        Assert.Equal(("<b>Heavy</b>", string.Empty), Ass(@"{\b700}Heavy"));
        Assert.Equal(("<c.yellow><i>both</i></c> plain", string.Empty), Ass(@"{\c&H00FFFF&\i1}both{\r} plain"));
        // Each line closes what it opened.
        Assert.Equal(("<i>one</i>\n<i>two</i>", string.Empty), Ass(@"{\i1}one\Ntwo"));
        // White is the usual colour: no tag.
        Assert.Equal(("text", string.Empty), Ass(@"{\c&HFFFFFF&}text"));
        Assert.Equal(("<c.red>red</c>", string.Empty), Ass(@"{\1c&H0000FF&}red"));
        // What WebVTT can't say goes, the text stays.
        Assert.Equal(("Sized", string.Empty), Ass(@"{\fs40\fnArial\pos(10,10)\blur2\t(\fs20)}Sized"));
    }

    [Fact]
    public void Placement()
    {
        Assert.Equal(("Top", " line:0"), Ass(@"{\an8}Top"));
        Assert.Equal(("Top left", " line:0 align:left"), Ass(@"{\an7}Top left"));
        Assert.Equal(("Middle", " line:50%,center"), Ass(@"{\an5}Middle"));
        Assert.Equal(("Right", " align:right"), Ass(@"{\an3}Right"));
        Assert.Equal(("Bottom", string.Empty), Ass(@"{\an2}Bottom"));
        // The first alignment wins; SSA's \a too (6: top centre).
        Assert.Equal(("x", " line:0"), Ass(@"{\an8}x{\an2}"));
        Assert.Equal(("old", " line:0"), Ass(@"{\a6}old"));
        Assert.Equal(("srt", " line:0"), Srt(@"{\an8}srt"));
    }

    [Fact]
    public void Drawings()
    {
        Assert.Equal(("Sign", string.Empty), Ass(@"{\pos(10,10)\p1}m 0 0 l 100 0 100 100 0 100{\p0}Sign"));
        Assert.Equal((string.Empty, " line:0 align:left"), Ass(@"{\an7\p2}m 0 0 l 10 0 10 10"));
        Assert.Equal(("Box text", string.Empty), Ass(@"{\pbo2}Box text"));
    }

    [Fact]
    public void RawTextEscaped()
    {
        Assert.Equal(("a &lt;b&gt; &amp; c", string.Empty), Ass("a <b> & c"));
    }

    [Fact]
    public void SrtTags()
    {
        Assert.Equal(("<i>kept</i> <b>too</b>", string.Empty), Srt("<i>kept</i> <b>too</b>"));
        Assert.Equal(("<c.red>red</c>", string.Empty), Srt("<font color=\"#ff0000\">red</font>"));
        Assert.Equal(("<c.lime>green</c>", string.Empty), Srt("<font color=green>green</font>"));
        Assert.Equal(("<c.white>face</c>", string.Empty), Srt("<font face=\"Arial\">face</font>"));
        Assert.Equal(("under", string.Empty), Srt("<u>under</u>"));
    }

    [Fact]
    public void InWebVtt()
    {
        var vtt = System.Text.Encoding.UTF8.GetString(StretchOutput.WebVtt("S_TEXT/ASS",
            [new MkvBlock(2, 1, System.Text.Encoding.UTF8.GetBytes(@"3,0,Default,,0,0,0,,{\an8\i1}Top\Nline"))]));
        Assert.Equal("WEBVTT\n\n00:00:02.000 --> 00:00:03.000 line:0\n<i>Top</i>\n<i>line</i>\n", vtt);
    }
}
