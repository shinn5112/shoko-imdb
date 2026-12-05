using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Plugin.Imdb.Index;

namespace Shoko.Plugin.Imdb;

public sealed class ImdbUpdateService(
    ImdbIndex index,
    ISystemService system,
    IMetadataService metadata,
    IMetadataRefreshService refresh,
    ILogger<ImdbUpdateService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromDays(7);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var setting = Environment.GetEnvironmentVariable("SHOKO_IMDB_AUTO_UPDATE");
        if (setting is not null && !bool.TryParse(setting, out _))
        {
            logger.LogError("SHOKO_IMDB_AUTO_UPDATE must be true or false; automatic IMDb updates are disabled.");
            return;
        }
        if (string.Equals(setting, "false", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation("Automatic IMDb dataset updates are disabled.");
            return;
        }

        try
        {
            await system.WaitForStartupAsync().WaitAsync(stoppingToken).ConfigureAwait(false);
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var updater = new ImdbDatasetUpdater(index, metadata, client);
            var queuedExistingIndex = false;
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = RetryInterval;
                try
                {
                    if (ImdbDatasetUpdater.IsDue(index, DateTimeOffset.UtcNow, Interval))
                    {
                        logger.LogInformation("Downloading and rebuilding the IMDb dataset index.");
                        var missingEpisodes = await updater.UpdateAsync(stoppingToken).ConfigureAwait(false);
                        if (missingEpisodes > 0)
                            logger.LogWarning("Skipped {MissingEpisodeCount} IMDb episodes missing from title.basics.", missingEpisodes);
                        queuedExistingIndex = false;
                        logger.LogInformation("IMDb dataset index updated successfully.");
                    }
                    if (index.Exists && !queuedExistingIndex)
                    {
                        var refreshed = await refresh.RefreshAllLinked(ImdbSource.Source, force: true, cancellationToken: stoppingToken).ConfigureAwait(false);
                        var searched = await refresh.AutoSearchAll(ImdbSource.Source, force: false, cancellationToken: stoppingToken).ConfigureAwait(false);
                        logger.LogInformation("Queued {RefreshCount} IMDb refreshes and {SearchCount} automatic searches.", refreshed, searched);
                        queuedExistingIndex = true;
                    }
                    delay = index.Exists
                        ? ImdbDatasetUpdater.NextDelay(index, DateTimeOffset.UtcNow, Interval)
                        : RetryInterval;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "IMDb automatic update or queueing failed; retrying in {RetryHours} hours.", RetryInterval.TotalHours);
                }
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "IMDb automatic update service could not start.");
        }
    }
}

public sealed class ImdbDatasetUpdater(ImdbIndex index, IMetadataService metadata, HttpClient client)
{
    private static readonly string[] Names =
        ["title.basics.tsv.gz", "title.episode.tsv.gz", "title.ratings.tsv.gz", "title.akas.tsv.gz"];

    public static bool IsDue(ImdbIndex index, DateTimeOffset now, TimeSpan interval) =>
        !index.Exists || now - File.GetLastWriteTimeUtc(index.Path) >= interval;

    public static TimeSpan NextDelay(ImdbIndex index, DateTimeOffset now, TimeSpan interval)
    {
        if (!index.Exists)
            return TimeSpan.Zero;
        var remaining = File.GetLastWriteTimeUtc(index.Path) + interval - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public async Task<int> UpdateAsync(CancellationToken cancellationToken = default)
    {
        var parent = Path.GetDirectoryName(index.Path)!;
        Directory.CreateDirectory(parent);
        var directory = Path.Combine(parent, ".imdb-download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var paths = new List<string>();
            foreach (var name in Names)
            {
                var path = Path.Combine(directory, name);
                using var response = await client.GetAsync(new Uri("https://datasets.imdbws.com/" + name),
                    HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                if (response.Content.Headers.ContentLength is { } length && destination.Length != length)
                    throw new InvalidDataException($"IMDb download {name} was incomplete.");
                paths.Add(path);
            }
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (index.Exists)
            {
                using var snapshot = index.Read();
                ids.UnionWith(snapshot.GetNonAnimationTitleIds());
            }
            ids.UnionWith(metadata.GetAllSeriesForSource(ImdbSource.Source).Select(series => series.ID.ID));
            ids.UnionWith(metadata.GetAllMoviesForSource(ImdbSource.Source).Select(movie => movie.ID.ID));
            var files = new ImdbDatasetFiles(paths[0], paths[1], paths[2], paths[3]);
            return await new ImdbIndexBuilder().BuildAsync(files, index.Path, ids, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
