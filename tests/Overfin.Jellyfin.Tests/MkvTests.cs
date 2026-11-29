using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Overfin.Jellyfin;
using Xunit;

public class MkvTests
{
    // ---- A small Matroska file, built here --------------------------------

    private static byte[] Id(uint id) =>
        id > 0xFFFFFF ? [(byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id]
        : id > 0xFFFF ? [(byte)(id >> 16), (byte)(id >> 8), (byte)id]
        : id > 0xFF ? [(byte)(id >> 8), (byte)id]
        : [(byte)id];

    // Sizes on 8 bytes: positions don't move as sizes change.
    private static byte[] Size(long n) => [0x01, (byte)(n >> 48), (byte)(n >> 40), (byte)(n >> 32), (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n];

    private static byte[] El(uint id, params byte[][] content)
    {
        var data = content.SelectMany(c => c).ToArray();
        return [.. Id(id), .. Size(data.Length), .. data];
    }

    private static byte[] UInt(ulong v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];

    private static byte[] Str(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] Block(int track, short relative, byte[] frame) =>
        [(byte)(0x80 | track), (byte)(relative >> 8), (byte)relative, 0, .. frame];

    private sealed record Line(int Cluster, short Relative, string Text);

    // A file of `clusters` clusters a second apart (ms ticks), a video
    // block in each, the subtitle track's lines where given; after the
    // clusters, `tail` (the Cues come first, so garbage there is only read
    // by a reader that walks too far).
    private static byte[] File(int clusters, IEnumerable<Line> lines, string codec = "S_TEXT/UTF8", byte[]? encodings = null,
        Func<string, byte[]>? frame = null, byte[]? tail = null)
    {
        frame ??= Encoding.UTF8.GetBytes;
        var info = El(0x1549A966, El(0x2AD7B1, UInt(1_000_000)));
        var tracks = El(0x1654AE6B,
            El(0xAE, El(0xD7, UInt(1)), El(0x83, UInt(1)), El(0x86, Str("V_MPEG4/ISO/AVC"))),
            El(0xAE, [.. El(0xD7, UInt(2)), .. El(0x83, UInt(0x11)), .. El(0x86, Str(codec)), .. (encodings ?? [])]));
        var byCluster = lines.GroupBy(l => l.Cluster).ToDictionary(g => g.Key, g => g.ToList());
        var clusterBytes = new List<byte[]>();
        for (var c = 0; c < clusters; c++)
        {
            var parts = new List<byte[]> { El(0xE7, UInt((ulong)(c * 1000))), El(0xA3, Block(1, 0, new byte[200])) };
            foreach (var l in byCluster.GetValueOrDefault(c, []))
            {
                parts.Add(El(0xA0, El(0xA1, Block(2, l.Relative, frame(l.Text))), El(0x9B, UInt(500))));
            }

            clusterBytes.Add(El(0x1F43B675, [.. parts]));
        }

        // Layout in the segment: SeekHead, Info, Tracks, Cues, clusters, tail.
        var seekHeadLength = El(0x114D9B74, Seek(0, 0), Seek(0, 0), Seek(0, 0)).Length;
        var infoAt = seekHeadLength;
        var tracksAt = infoAt + info.Length;
        var cuesAt = tracksAt + tracks.Length;
        byte[] Cues(long clustersAt)
        {
            var points = new List<byte[]>();
            var at = clustersAt;
            for (var c = 0; c < clusters; c++)
            {
                if (c % 3 == 0) // the index lists every third cluster
                {
                    points.Add(El(0xBB, El(0xB3, UInt((ulong)(c * 1000))), El(0xB7, El(0xF7, UInt(1)), El(0xF1, UInt((ulong)at)))));
                }

                at += clusterBytes[c].Length;
            }

            return El(0x1C53BB6B, [.. points]);
        }

        var cuesLength = Cues(0).Length;
        var cues = Cues(cuesAt + cuesLength);
        var seekHead = El(0x114D9B74, Seek(0x1549A966, infoAt), Seek(0x1654AE6B, tracksAt), Seek(0x1C53BB6B, cuesAt));
        var segment = El(0x18538067, seekHead, info, tracks, cues, [.. clusterBytes.SelectMany(c => c)], tail ?? []);
        return [.. El(0x1A45DFA3, El(0x4282, Str("matroska"))), .. segment];

        static byte[] Seek(uint id, long at) => El(0x4DBB, El(0x53AB, Id(id).Length < 4 ? [.. new byte[4 - Id(id).Length], .. Id(id)] : Id(id)), El(0x53AC, UInt((ulong)at)));
    }

    private static (string Codec, List<MkvBlock> Blocks)? Read(byte[] file, double from, double to) =>
        Mkv.ReadFrom(new MemoryStream(file, false), 1, from, to, NoLimit, CancellationToken.None);

    private static readonly Line[] Lines =
    [
        new(1, 200, "one"), new(4, 100, "two"), new(4, 900, "three"), new(7, 0, "four"), new(12, 300, "five"),
    ];

    // ---- What it reads -----------------------------------------------------

    [Fact]
    public void OnlyTheStretch()
    {
        var read = Read(File(20, Lines), 4.5, 12);
        Assert.NotNull(read);
        Assert.Equal("S_TEXT/UTF8", read.Value.Codec);
        Assert.Equal(["three", "four"], read.Value.Blocks.Select(b => Encoding.UTF8.GetString(b.Data)));
        Assert.Equal([4.9, 7.0], read.Value.Blocks.Select(b => b.Start));
        Assert.All(read.Value.Blocks, b => Assert.Equal(0.5, b.Duration));
    }

    // A sparse track: it stops at the first cluster after the stretch, never
    // reading on to the next line (garbage after the clusters proves it).
    [Fact]
    public void StopsAfterTheStretch()
    {
        var garbage = Enumerable.Repeat((byte)0xFF, 64).ToArray();
        var read = Read(File(20, [new(1, 0, "only")], tail: garbage), 0, 3);
        Assert.Equal(["only"], read!.Value.Blocks.Select(b => Encoding.UTF8.GetString(b.Data)));
        // Reading to the end does reach the garbage, and gives up.
        Assert.Null(Read(File(20, [new(1, 0, "only")], tail: garbage), 0, 100));
    }

    [Fact]
    public void WebVtt()
    {
        var read = Read(File(20, [new(2, 0, "Hi\r\nthere"), new(3, 0, "a --> b")]), 0, 10)!.Value;
        Assert.Equal("WEBVTT\n\n00:00:02.000 --> 00:00:02.500\nHi\nthere\n\n00:00:03.000 --> 00:00:03.500\na -> b\n",
            Encoding.UTF8.GetString(StretchOutput.WebVtt(read.Codec, read.Blocks)));
        Assert.Equal("Hello\nworld here", StretchOutput.AssText(@"3,0,Default,,0,0,0,,{\i1}Hello\Nworld\hhere"));
        // A drawing (a sign's shape) is no text; \pos and \pbo aren't drawing modes.
        Assert.Equal("Sign", StretchOutput.AssText(@"3,0,Default,,0,0,0,,{\pos(10,10)\p1}m 0 0 l 100 0 100 100 0 100{\p0}Sign"));
        Assert.Equal("", StretchOutput.AssText(@"3,0,Default,,0,0,0,,{\an7\p2}m 0 0 l 10 0 10 10"));
        Assert.Equal("Box text", StretchOutput.AssText(@"3,0,Default,,0,0,0,,{\pbo2}Box text"));
    }

    // PGS, zlib-compressed as mkvmerge stores it: each segment gets its .sup
    // header, at the block's time.
    [Fact]
    public void PicturesCompressed()
    {
        var zlib = El(0x6D80, El(0x6240, El(0x5034, El(0x4254, UInt(0)))));
        byte[] Compress(string s)
        {
            var segments = new byte[] { 0x16, 0, 2, 0xAA, 0xBB, 0x80, 0, 0 };
            var output = new MemoryStream();
            using (var z = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
            {
                z.Write(segments);
            }

            return output.ToArray();
        }

        var read = Read(File(5, [new(2, 0, "x")], "S_HDMV/PGS", zlib, Compress), 0, 5)!.Value;
        var sup = StretchOutput.Sup(read.Blocks);
        Assert.Equal(new byte[]
        {
            (byte)'P', (byte)'G', 0, 2, 0xBF, 0x20, 0, 0, 0, 0, 0x16, 0, 2, 0xAA, 0xBB,
            (byte)'P', (byte)'G', 0, 2, 0xBF, 0x20, 0, 0, 0, 0, 0x80, 0, 0,
        }, sup);
    }

    // Not Matroska, damaged, or not a subtitle track: not read here.
    [Fact]
    public void GivesUp()
    {
        Assert.Null(Mkv.ReadFrom(new MemoryStream(Encoding.ASCII.GetBytes("not a matroska file at all"), false), 1, 0, 10, NoLimit, CancellationToken.None));
        // A position the file can't have (as a FileStream answers one that
        // overflowed to a negative number): null, for ffmpeg to read it.
        Assert.Null(Mkv.ReadFrom(new Strict(File(10, Lines)), 1, 0, 10, NoLimit, CancellationToken.None));
        Assert.Null(Mkv.ReadFrom(new MemoryStream(File(5, Lines), false), 0, 0, 10, NoLimit, CancellationToken.None)); // the video track
        var cut = File(5, Lines)[..^10]; // cut off inside its last cluster
        Assert.Null(Read(cut, 0, 10));
        var bzip = El(0x6D80, El(0x6240, El(0x5034, El(0x4254, UInt(1)))));
        Assert.Null(Read(File(5, Lines, encodings: bzip), 0, 10));
    }

    private const long NoLimit = long.MaxValue;

    // ---- Hostile files --------------------------------------------------------

    private const uint ClusterId = 0x1F43B675;

    // Where the n-th element of that ID starts (its ID's first byte).
    private static int At(byte[] file, uint id, int n = 0)
    {
        var pattern = Id(id);
        for (var i = 0; i + pattern.Length <= file.Length; i++)
        {
            if (file.AsSpan(i, pattern.Length).SequenceEqual(pattern) && n-- == 0)
            {
                return i;
            }
        }

        throw new InvalidOperationException("no such element");
    }

    // Says the element at `at` (its ID's first byte) is `size` bytes: its
    // 8-byte size rewritten, nothing else.
    private static void Claim(byte[] file, int at, uint id, long size) => Size(size).CopyTo(file, at + Id(id).Length);

    // The size the element at `at` claims.
    private static ulong ClaimedAt(byte[] file, int at, uint id)
    {
        ulong v = 0;
        foreach (var b in file.AsSpan(at + Id(id).Length + 1, 7))
        {
            v = (v << 8) | b;
        }

        return v;
    }

    // Reads with the bytes this thread allocated meanwhile.
    private static ((string Codec, List<MkvBlock> Blocks)? Read, long Allocated) Measured(byte[] file, double from, double to)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var read = Read(file, from, to);
        return (read, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // A cluster that claims 2^50 bytes, its Timestamp 1.9 GB: within its
    // cluster, but not within the file. Refused, with nothing allocated for
    // it (it was a 1.9 GB buffer, then as much read).
    [Fact]
    public void HugeTimestampRefused()
    {
        var file = File(5, Lines);
        var cluster = At(file, ClusterId);
        Claim(file, cluster, ClusterId, 1L << 50);
        Claim(file, cluster + 12, 0xE7, 1_900_000_000);
        var (read, allocated) = Measured(file, 0, 10);
        Assert.Null(read);
        Assert.True(allocated < 16 << 20, $"{allocated} bytes allocated");
    }

    // The same, the cluster within the file this time: a Timestamp is at
    // most 8 bytes, never read longer.
    [Fact]
    public void LongTimestampRefused()
    {
        var file = File(5, Lines);
        var cluster = At(file, ClusterId);
        Claim(file, cluster + 12, 0xE7, 100); // the cluster's video block is longer
        Assert.Null(Read(file, 0, 10));
    }

    // A cluster that claims more than the file holds is refused before
    // anything in it is read.
    [Fact]
    public void ClusterPastTheFileRefused()
    {
        var file = File(5, Lines);
        Claim(file, At(file, ClusterId, 0), ClusterId, 1L << 50);
        Assert.Null(Read(file, 0, 10));
        // Once the cluster says its real size again, it reads.
        Assert.NotNull(Read(File(5, Lines), 0, 10));
    }

    // A BlockGroup's BlockDuration of 1.9 GB, in a group and a cluster
    // that claim enough to hold it: refused, nothing allocated for it.
    [Fact]
    public void HugeBlockDurationRefused()
    {
        var file = File(5, [new(0, 0, "x")]);
        var cluster = At(file, ClusterId);
        var group = cluster + 12 + 13 + (9 + 204); // cluster header, Timestamp, video SimpleBlock
        Assert.Equal(0xA0, file[group]);
        var duration = group + 9 + 9 + 5; // group header, Block (header, 4 + 1 bytes)
        Assert.Equal(0x9B, file[duration]);
        Claim(file, cluster, ClusterId, 1L << 50);
        Claim(file, group, 0xA0, 1L << 49);
        Claim(file, duration, 0x9B, 1_900_000_000);
        var (read, allocated) = Measured(file, 0, 10);
        Assert.Null(read);
        Assert.True(allocated < 16 << 20, $"{allocated} bytes allocated");
        // And one of 9 bytes, within everything: a duration is at most 8.
        var nine = File(5, [new(0, 0, "x")]);
        Assert.NotNull(Read(nine, 0, 10));
        // Each grows by the 5 bytes the duration now takes of what follows.
        Claim(nine, cluster, ClusterId, (long)ClaimedAt(nine, cluster, ClusterId) + 5);
        Claim(nine, group, 0xA0, 14 + 9 + 9);
        Claim(nine, duration, 0x9B, 9);
        Assert.Null(Read(nine, 0, 10));
    }

    // Kept blocks have a total limit, checked as they're read: past it, the
    // stretch is given up (ffmpeg, within its own output limit).
    [Fact]
    public void KeptBlocksLimited()
    {
        var big = new string('a', 1000);
        var lines = Enumerable.Range(0, 20).Select(c => new Line(c, 0, big)).ToArray();
        var file = File(20, lines);
        var all = Mkv.ReadFrom(new MemoryStream(file, false), 1, 0, 30, 1 << 20, CancellationToken.None);
        Assert.Equal(20, all!.Value.Blocks.Count);
        Assert.Null(Mkv.ReadFrom(new MemoryStream(file, false), 1, 0, 30, 5000, CancellationToken.None));
        // A limit below one block: not even that one is read.
        Assert.Null(Mkv.ReadFrom(new MemoryStream(file, false), 1, 0, 30, 500, CancellationToken.None));
        // It counts what was kept, not what was walked: a stretch of three
        // blocks within the limit reads, the other blocks around it skipped.
        var three = Mkv.ReadFrom(new MemoryStream(file, false), 1, 6, 9, 5000, CancellationToken.None);
        Assert.Equal(3, three!.Value.Blocks.Count);
    }

    // The cancel (the time limit) is heeded inside one cluster: a single
    // huge one of tiny elements no longer runs past it.
    [Fact]
    public void CancelledInsideACluster()
    {
        var voids = Enumerable.Repeat(El(0xEC), 100_000).SelectMany(v => v).ToArray();
        var file = File(1, [new(0, 0, "x")]);
        var cluster = At(file, ClusterId);
        var clusterSize = (int)(file.Length - cluster - 12);
        // The cluster's elements, then the voids, all of it the cluster's.
        file = [.. file, .. voids];
        Claim(file, cluster, ClusterId, clusterSize + voids.Length);
        Assert.NotNull(Read(file, 0, 10)); // a valid file, read whole
        using var cancel = new CancellationTokenSource();
        var stream = new CancelsAt(file, cluster + 100_000, cancel);
        Assert.ThrowsAny<OperationCanceledException>(() => Mkv.ReadFrom(stream, 1, 0, 10, NoLimit, cancel.Token));
        Assert.True(stream.Position < file.Length, "read to its end");
    }

    // A stream that cancels once it's read past a position.
    private sealed class CancelsAt(byte[] data, long at, CancellationTokenSource cancel) : MemoryStream(data, false)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position > at)
            {
                cancel.Cancel();
            }

            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            if (Position > at)
            {
                cancel.Cancel();
            }

            return base.Read(buffer);
        }

        public override int ReadByte()
        {
            if (Position > at)
            {
                cancel.Cancel();
            }

            return base.ReadByte();
        }
    }

    // A stream that refuses every position after the first cluster, as a
    // FileStream does a negative one.
    private sealed class Strict(byte[] data) : MemoryStream(data, false)
    {
        public override long Position
        {
            get => base.Position;
            set => base.Position = value > 200 ? throw new ArgumentOutOfRangeException(nameof(value)) : value;
        }

        public override long Seek(long offset, SeekOrigin loc) =>
            loc == SeekOrigin.Begin && offset > 200 ? throw new ArgumentOutOfRangeException(nameof(offset)) : base.Seek(offset, loc);
    }
}
