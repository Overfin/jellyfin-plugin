using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Overfin.Jellyfin;

/// <summary>Why a run of ffmpeg gave nothing.</summary>
internal enum RunFailure
{
    None,

    /// <summary>It took longer than its time limit.</summary>
    TooSlow,

    /// <summary>It wrote more than its size limit.</summary>
    TooLarge,

    /// <summary>It ended with an error.</summary>
    Failed,
}

/// <summary>
/// Runs Jellyfin's ffmpeg with fixed arguments, no shell, a few at once,
/// each within a time and a size limit (SECURITY.md rule 6).
/// </summary>
internal static class Ffmpeg
{
    /// <summary>How many run at once; others wait for their turn.</summary>
    private static readonly SemaphoreSlim Slots = new(4);

    /// <summary>How long one run may take.</summary>
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs ffmpeg and gives what it wrote to its standard output, or why it
    /// gave nothing. Its own messages are read and dropped.
    /// </summary>
    public static async Task<(byte[] Output, RunFailure Failure)> Run(string ffmpeg, IReadOnlyList<string> args, int maxBytes, CancellationToken cancel)
    {
        await Slots.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var start = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args)
            {
                start.ArgumentList.Add(a);
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg didn't start");
            process.StandardInput.Close();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeLimit);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            try
            {
                var output = new MemoryStream();
                var buffer = new byte[81920];
                int n;
                while ((n = await process.StandardOutput.BaseStream.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0)
                {
                    if (output.Length + n > maxBytes)
                    {
                        Kill(process);
                        return ([], RunFailure.TooLarge);
                    }

                    output.Write(buffer, 0, n);
                }

                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                await errors.ConfigureAwait(false);
                return process.ExitCode == 0 ? (output.ToArray(), RunFailure.None) : ([], RunFailure.Failed);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                cancel.ThrowIfCancellationRequested();
                return ([], RunFailure.TooSlow);
            }
            finally
            {
                // Whatever ended the read (a pipe error as well as a
                // cancel): ffmpeg doesn't outlive it. Disposing the Process
                // object leaves the process itself running.
                Kill(process);
            }
        }
        finally
        {
            Slots.Release();
        }
    }

    /// <summary>
    /// Runs other work on a file within the same limits: a slot among the
    /// few, the time limit. Its value, or why there's none. The work must
    /// heed its token: its slot is kept until it has really ended, so work
    /// past its time never runs beside the few.
    /// </summary>
    public static async Task<(T? Value, RunFailure Failure)> Within<T>(Func<CancellationToken, T?> work, CancellationToken cancel)
        where T : class
    {
        await Slots.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeLimit);
            try
            {
                // The work itself is awaited, never abandoned at the limit:
                // it stops on its token, and the slot is released after it.
                return (await Task.Run(() => work(limit.Token), limit.Token).ConfigureAwait(false), RunFailure.None);
            }
            catch (OperationCanceledException)
            {
                cancel.ThrowIfCancellationRequested();
                return (null, RunFailure.TooSlow);
            }
        }
        finally
        {
            Slots.Release();
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It had ended already.
        }
    }
}
