using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Overfin.Jellyfin.Tests;

// Ffmpeg's runs, with a shell standing in for ffmpeg: what it writes
// given back; more than the size limit, stopped; an error exit, a
// failure; its own messages read and dropped, however many; the caller
// giving up, its cancellation; four at once, the others waiting.
public class FfmpegTests
{
    private static Task<(byte[] Output, RunFailure Failure)> Sh(string script, int maxBytes = 1 << 20, CancellationToken cancel = default) =>
        Ffmpeg.Run("/bin/sh", ["-c", script], maxBytes, cancel);

    [Fact]
    public async Task GivesWhatItWrote()
    {
        var (output, failure) = await Sh("printf 'a frame'");
        Assert.Equal(RunFailure.None, failure);
        Assert.Equal("a frame", Encoding.ASCII.GetString(output));
    }

    [Fact]
    public async Task StopsPastTheSizeLimit()
    {
        var watch = Stopwatch.StartNew();
        var (output, failure) = await Sh("yes", maxBytes: 100_000);
        Assert.Equal(RunFailure.TooLarge, failure);
        Assert.Empty(output);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AnErrorExitIsAFailure()
    {
        var (output, failure) = await Sh("printf partial; exit 3");
        Assert.Equal(RunFailure.Failed, failure);
        Assert.Empty(output);
    }

    [Fact]
    public async Task ItsMessagesAreDrained()
    {
        // More than a pipe holds, on its error stream, before its output.
        var (output, failure) = await Sh("head -c 2000000 /dev/zero >&2; printf ok");
        Assert.Equal(RunFailure.None, failure);
        Assert.Equal("ok", Encoding.ASCII.GetString(output));
    }

    [Fact]
    public async Task TheCallerGivingUpIsACancellation()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sh("sleep 20", cancel: cancel.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task FourAtOnce()
    {
        var watch = Stopwatch.StartNew();
        var runs = Enumerable.Range(0, 5).Select(_ => Sh("sleep 1; printf x")).ToList();
        var results = await Task.WhenAll(runs);
        Assert.All(results, r => Assert.Equal(RunFailure.None, r.Failure));
        // The fifth waited for one of the four.
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(1.9), $"{watch.Elapsed}");
    }

    [Fact]
    public async Task OtherWorkWithinTheSameLimits()
    {
        var (value, failure) = await Ffmpeg.Within(_ => "read", default);
        Assert.Equal(RunFailure.None, failure);
        Assert.Equal("read", value);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Ffmpeg.Within<string>(_ => "never", cancel.Token));
    }

    // Cancelled, Within answers only once the work has ended: its slot is
    // never handed to another while it still reads.
    [Fact]
    public async Task WorkEndsBeforeItsSlotIsFreed()
    {
        using var cancel = new CancellationTokenSource();
        var ended = false;
        var within = Ffmpeg.Within<string>(token =>
        {
            token.WaitHandle.WaitOne();
            Thread.Sleep(300); // still reading a little after the cancel
            ended = true;
            token.ThrowIfCancellationRequested();
            return "late";
        }, cancel.Token);
        await Task.Delay(100);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => within);
        Assert.True(ended);
    }
}
