using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Release;
using Shoko.Plugin.Imdb.Index;

namespace Shoko.Plugin.Imdb.Release;

/// <summary>
///   Identifies a file as an IMDb episode or movie from its file name. Ambiguous
///   or incomplete names are left unrecognized.
/// </summary>
public sealed class ImdbReleaseProvider(ImdbIndex index) : IReleaseInfoProvider
{
    public string Name => "IMDb";
    public string? Description => "Identifies files by file name against the local IMDb index. Only unambiguous matches are saved.";
    public bool IsConfigured => index.Exists;
    public string? NotConfiguredReason => IsConfigured ? null : $"IMDb index not found at {index.Path}. Build an index first.";
    public int? MaxConcurrentJobs => 2;

    public Task<ReleaseInfo?> GetReleaseInfoForVideo(ReleaseInfoContext context, CancellationToken cancellationToken)
    {
        var video = context.Video;
        var names = video.Files.Select(file => file.FileName).Append(video.EarliestKnownName)
            .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).ToList();
        using var snapshot = index.Read();
        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FilenameParser.Parse(name!) is not { } parsed || Match(snapshot, parsed) is not { } ids)
                continue;
            return Task.FromResult<ReleaseInfo?>(new ReleaseInfo
            {
                ID = $"imdb://{video.ED2K}+{video.Size}",
                OriginalFilename = name,
                FileSize = video.Size,
                Comment = "Matched by file name against the IMDb index.",
                DeferToNext = true,
                CrossReferences = [new ReleaseVideoCrossReference { IDs = [.. ids] }]
            });
        }
        return Task.FromResult<ReleaseInfo?>(null);
    }

    public Task<ReleaseInfo?> GetReleaseInfoById(string releaseId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("IMDb releases are matched by file name and cannot be looked up by ID.");

    public static IReadOnlyList<MetadataGuid>? Match(ImdbSnapshot snapshot, ParsedFilename parsed)
    {
        var isEpisode = parsed.Episode.HasValue;
        var titles = parsed.TitleVariants
            .SelectMany(variant => snapshot.FindByTitle(variant, isEpisode, parsed.Year))
            .DistinctBy(title => title.Id).ToList();
        if (titles.Count != 1)
            return null;
        var title = titles[0];
        if (!isEpisode)
            return title.IsMovie ? [Id(MetadataEntityType.Movie, title.Id)] : null;
        if (!title.IsSeries)
            return null;

        var episodes = snapshot.GetEpisodes(title.Id);
        var season = parsed.Season;
        if (season is null)
        {
            // Absolute numbers only make sense when the series has a single numbered season.
            var seasons = episodes.Where(episode => episode.EpisodeNumber.HasValue && episode.SeasonNumber is > 0)
                .Select(episode => episode.SeasonNumber!.Value).Distinct().ToList();
            if (seasons.Count != 1)
                return null;
            season = seasons[0];
        }
        var matches = episodes.Where(episode => episode.SeasonNumber == season && episode.EpisodeNumber == parsed.Episode).ToList();
        return matches.Count == 1
            ? [Id(MetadataEntityType.Episode, matches[0].Title.Id), Id(MetadataEntityType.Series, title.Id)]
            : null;
    }

    private static MetadataGuid Id(MetadataEntityType kind, string id) => new(ImdbSource.Source, kind, id);
}
