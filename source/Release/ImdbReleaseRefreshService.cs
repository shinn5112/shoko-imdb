using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Services;

namespace Shoko.Plugin.Imdb.Release;

/// <summary>Fetches IMDb metadata for series and movies named by a saved release, when not stored yet.</summary>
public sealed class ImdbReleaseRefreshService(
    IVideoReleaseService releases,
    IMetadataService metadata,
    IMetadataRefreshService refresh,
    ILogger<ImdbReleaseRefreshService> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        releases.ReleaseSaved += OnReleaseSaved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        releases.ReleaseSaved -= OnReleaseSaved;
        return Task.CompletedTask;
    }

    private async void OnReleaseSaved(object? sender, VideoReleaseSavedEventArgs args)
    {
        try
        {
            var ids = args.ReleaseInfo.CrossReferences.SelectMany(reference => reference.IDs)
                .Where(id => id.Source == ImdbSource.Source &&
                    (id.EntityType == MetadataEntityType.Series || id.EntityType == MetadataEntityType.Movie))
                .Distinct();
            foreach (var id in ids)
            {
                var stored = id.EntityType == MetadataEntityType.Series ? metadata.GetSeries(id) is not null : metadata.GetMovie(id) is not null;
                if (!stored)
                    await refresh.RefreshEntry(id).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not queue IMDb metadata refreshes for a saved release.");
        }
    }
}
