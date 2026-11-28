using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Overfin.Jellyfin;

/// <summary>
/// Gives Jellyfin's media segments table an index on the item, under a
/// name of the plugin's own, when Jellyfin starts. Jellyfin looks an
/// item's segments up by item, and without one each lookup read the whole
/// table: on a library of 20,731 films and episodes with 36,266 segments,
/// 12 ms a lookup, 0.5 ms with it. Jellyfin's own index, if it adds one,
/// sits beside it. SQLite only, Jellyfin's database by default.
/// </summary>
public sealed class SegmentIndex(IDbContextFactory<JellyfinDbContext> factory, ILogger<SegmentIndex> log) : IHostedService
{
    /// <summary>The index's name.</summary>
    internal const string Name = "IX_Overfin_MediaSegments_ItemId";

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            if (db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) != true)
            {
                log.LogInformation("Overfin: media segments' index left alone: the database isn't SQLite ({Provider})", db.Database.ProviderName);
                return;
            }

            await db.Database.ExecuteSqlRawAsync($"CREATE INDEX IF NOT EXISTS \"{Name}\" ON \"MediaSegments\" (\"ItemId\")", cancellationToken).ConfigureAwait(false);
            log.LogInformation("Overfin: media segments are indexed by item");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Without it segments are read all the same, only slower.
            log.LogWarning(e, "Overfin: indexing media segments by item failed");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
