using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Video.Release;
using Shoko.Plugin.Imdb.Index;

namespace Shoko.Plugin.Imdb.Release;

/// <summary>Lets releases name IMDb series, episodes and movies that exist in the local index.</summary>
public sealed class ImdbReleaseCrossReferenceValidator(ImdbIndex index) : IReleaseCrossReferenceValidator
{
    public string Name => "IMDb";

    public MetadataEntityScope Scope { get; } = MetadataEntityScope.ForSource(
        ImdbSource.Source, MetadataEntityType.Series, MetadataEntityType.Episode, MetadataEntityType.Movie);

    public Task<ReleaseCrossReferenceValidationResult?> Validate(
        ReleaseCrossReferenceValidationContext context, CancellationToken cancellationToken)
    {
        if (!index.Exists)
            return Task.FromResult<ReleaseCrossReferenceValidationResult?>(ReleaseCrossReferenceValidationResult.Valid());

        var ids = context.CrossReference.IDs;
        var imdb = ids.Where(id => id.Source == ImdbSource.Source).ToList();
        if (imdb.Count(id => id.EntityType != MetadataEntityType.Series) != 1)
            return Task.FromResult<ReleaseCrossReferenceValidationResult?>(
                ReleaseCrossReferenceValidationResult.Invalid("A cross-reference must name exactly one IMDb episode or movie."));

        using var snapshot = index.Read();
        var target = imdb.Single(id => id.EntityType != MetadataEntityType.Series);
        string? seriesID = null;
        if (target.EntityType == MetadataEntityType.Episode)
        {
            seriesID = snapshot.GetEpisodeParentId(target.ID);
            if (seriesID is null)
                return Invalid($"IMDb episode {target.ID} is not in the index.");
        }
        else if (snapshot.GetTitle(target.ID) is not { IsMovie: true })
            return Invalid($"IMDb movie {target.ID} is not in the index.");

        var seriesIDs = imdb.Where(id => id.EntityType == MetadataEntityType.Series).Select(id => id.ID).ToList();
        if (seriesID is null ? seriesIDs.Count != 0 : seriesIDs.Count > 1 || seriesIDs.Count == 1 && seriesIDs[0] != seriesID)
            return Invalid("The IMDb series does not match the episode.");
        if (seriesID is not null && seriesIDs.Count == 0)
            return Task.FromResult<ReleaseCrossReferenceValidationResult?>(ReleaseCrossReferenceValidationResult.Corrected(
                ids.Append(new MetadataGuid(ImdbSource.Source, MetadataEntityType.Series, seriesID))));
        return Task.FromResult<ReleaseCrossReferenceValidationResult?>(ReleaseCrossReferenceValidationResult.Valid());
    }

    private static Task<ReleaseCrossReferenceValidationResult?> Invalid(string reason) =>
        Task.FromResult<ReleaseCrossReferenceValidationResult?>(ReleaseCrossReferenceValidationResult.Invalid(reason));
}
