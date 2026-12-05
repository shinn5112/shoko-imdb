using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Matching;
using Shoko.Abstractions.Metadata.Providers;
using Shoko.Abstractions.Metadata.Search;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Storage;
using Shoko.Abstractions.Metadata.Stub;
using Shoko.Plugin.Imdb.Index;

namespace Shoko.Plugin.Imdb;

public sealed partial class ImdbMetadataProvider(
    ImdbIndex index,
    IMetadataSeriesStore seriesStore,
    IMetadataMovieStore movieStore,
    IMetadataTagStore tagStore,
    IMetadataCrossReferenceStore crossReferences,
    IMetadataMatchingEngine matchingEngine,
    IMetadataService metadataService,
    IMetadataLinkingService linkingService,
    IMetadataProviderManager providerManager,
    ILogger<ImdbMetadataProvider> logger) : IMetadataSeriesLinkingProvider, IMetadataMovieLinkingProvider, IMetadataAutoLinkingProvider
{
    private const int SyntheticNumberStart = 1_000_000_000;

    public string Name => "IMDb";
    public string? Description => "IMDb non-commercial dataset metadata.";
    public MetadataSource Source => ImdbSource.Source;
    public bool AutoLinkByDefault => true;
    public bool IsConfigured => index.Exists;
    public string? NotConfiguredReason => IsConfigured ? null : $"IMDb index not found at {index.Path}. Build an index first.";
    public int? MaxConcurrentJobs => 2;
    public IReadOnlySet<MetadataEntityType> LinkableEntityTypes { get; } =
        new HashSet<MetadataEntityType> { MetadataEntityType.Series, MetadataEntityType.Episode, MetadataEntityType.Movie };

    public Task<IReadOnlyList<MetadataAutoLinkCandidate>> FindAutoLinks(int anidbAnimeID, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var anime = metadataService.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series,
            anidbAnimeID.ToString(CultureInfo.InvariantCulture))) as IAnidbAnime
            ?? metadataService.GetShokoSeriesByAnidbID(anidbAnimeID)?.AnidbAnime;
        if (anime is null)
        {
            logger.LogWarning("AniDB anime {AnimeID} is not available locally.", anidbAnimeID);
            return Task.FromResult<IReadOnlyList<MetadataAutoLinkCandidate>>([]);
        }
        if (anime.Restricted && !providerManager.MetadataProviders.Any(info =>
            info.Source == Source && info.IsAutoLinker && info.AutoLinkRestricted))
            return Task.FromResult<IReadOnlyList<MetadataAutoLinkCandidate>>([]);

        using var snapshot = index.Read();
        var ids = anime.CrossSourceIDs
            .Where(id => id.Source == Source)
            .Select(id => (ID: id, Origin: MetadataAutoLinkOrigin.AnidbResource))
            .Concat(linkingService.GetCrossSourceHints(Source, anidbAnimeID)
                .Where(hint => hint.AnidbEpisodeID is null && hint.ID.Source == Source)
                .Select(hint => (hint.ID, Origin: MetadataAutoLinkOrigin.CrossSourceLink)));
        var hints = ids
            .Where(item => item.ID.EntityType == MetadataEntityType.Series || item.ID.EntityType == MetadataEntityType.Movie)
            .Select(item => (item.Origin, Title: snapshot.GetTitle(item.ID.ID)))
            .Where(item => item.Title is not null && (!item.Title.IsAdult || anime.Restricted) &&
                (IsSeries(item.Title) || IsMovie(item.Title)))
            .DistinctBy(item => item.Title!.Id).ToList();
        if (hints.Count == 1)
        {
            var (origin, title) = hints[0];
            MetadataSearchResult result = IsSeries(title!) ? SeriesResult(snapshot, title!) : MovieResult(snapshot, title!);
            return Task.FromResult<IReadOnlyList<MetadataAutoLinkCandidate>>([new()
            {
                Result = result, AnidbAnimeID = anidbAnimeID, MatchRating = MatchRating.FirstAvailable,
                Origin = origin, IsLocal = true
            }]);
        }
        if (hints.Count > 1 || anime.AirDate?.Year is not { } year)
            return Task.FromResult<IReadOnlyList<MetadataAutoLinkCandidate>>([]);

        var series = anime.Type switch
        {
            AnimeType.TV => true,
            AnimeType.Movie => false,
            _ => (bool?)null
        };
        if (series is null)
            return Task.FromResult<IReadOnlyList<MetadataAutoLinkCandidate>>([]);
        var matches = new Dictionary<string, ImdbTitle>(StringComparer.Ordinal);
        foreach (var name in anime.Titles.Select(title => title.Value.Trim()).Where(name => name.Length >= 4).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var title in snapshot.FindExact(name, year, series.Value, anime.Restricted))
                matches[title.Id] = title;
            if (matches.Count > 1)
                return Task.FromResult<IReadOnlyList<MetadataAutoLinkCandidate>>([]);
        }
        if (matches.Count != 1)
            return Task.FromResult<IReadOnlyList<MetadataAutoLinkCandidate>>([]);
        var match = matches.Values.Single();
        MetadataSearchResult candidate = series.Value ? SeriesResult(snapshot, match) : MovieResult(snapshot, match);
        return Task.FromResult<IReadOnlyList<MetadataAutoLinkCandidate>>([new()
        {
            Result = candidate, AnidbAnimeID = anidbAnimeID, MatchRating = MatchRating.TitleMatches, IsLocal = true
        }]);
    }

    public Task<(IReadOnlyList<MetadataSeriesSearchResult> Page, int TotalCount)> SearchSeries(
        MetadataSearchOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot = index.Read();
        if (options.Types is { Count: > 0 } && !options.Types.Contains(AnimeType.TV))
            return Task.FromResult<(IReadOnlyList<MetadataSeriesSearchResult>, int)>(([], 0));
        var (titles, total) = snapshot.Search(options.Query, true, options.IncludeRestricted, options.Year, options.Page, options.PageSize);
        return Task.FromResult< (IReadOnlyList<MetadataSeriesSearchResult>, int)>(
            (titles.Select(title => SeriesResult(snapshot, title)).ToList(), total));
    }

    public Task<(IReadOnlyList<MetadataMovieSearchResult> Page, int TotalCount)> SearchMovies(
        MetadataSearchOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot = index.Read();
        var (titles, total) = snapshot.Search(options.Query, false, options.IncludeRestricted, options.Year, options.Page, options.PageSize);
        return Task.FromResult<(IReadOnlyList<MetadataMovieSearchResult>, int)>(
            (titles.Select(title => MovieResult(snapshot, title)).ToList(), total));
    }

    public Task<MetadataSeriesSearchResult?> LookupSeries(MetadataGuid id, CancellationToken cancellationToken = default)
    {
        ValidateID(id, MetadataEntityType.Series);
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot = index.Read();
        var title = snapshot.GetTitle(id.ID);
        return Task.FromResult(title is not null && IsSeries(title) ? SeriesResult(snapshot, title) : null);
    }

    public Task<MetadataMovieSearchResult?> LookupMovie(MetadataGuid id, CancellationToken cancellationToken = default)
    {
        ValidateID(id, MetadataEntityType.Movie);
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot = index.Read();
        var title = snapshot.GetTitle(id.ID);
        return Task.FromResult(title is not null && IsMovie(title) ? MovieResult(snapshot, title) : null);
    }

    public Task RefreshSeries(MetadataGuid id, MetadataRefreshOptions options, CancellationToken cancellationToken = default)
    {
        ValidateID(id, MetadataEntityType.Series);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot = index.Read();
        var title = snapshot.GetTitle(id.ID);
        if (title is null || !IsSeries(title))
            throw new InvalidOperationException($"IMDb series {id.ID} is not present in the index.");
        var episodes = snapshot.GetEpisodes(id.ID);
        var stored = seriesStore.GetSeries(id);
        var incomingIDs = episodes.Select(episode => episode.Title.Id).ToHashSet(StringComparer.Ordinal);
        if (stored is not null && stored.Episodes.Any(episode => !incomingIDs.Contains(episode.ID.ID)))
            throw new InvalidDataException($"IMDb index is missing previously stored episodes of {id.ID}; refusing a destructive refresh.");

        var seasons = episodes.Where(episode => episode.SeasonNumber.HasValue).Select(episode => episode.SeasonNumber!.Value)
            .Distinct().Order().Select(number => new MetadataSeasonData { ID = SeasonID(id.ID, number), SeasonNumber = number }).ToList();
        var used = episodes.Where(episode => episode.EpisodeNumber.HasValue)
            .Select(episode => (episode.SeasonNumber, episode.EpisodeNumber!.Value)).ToHashSet();
        var synthetic = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var episode in episodes.Where(episode => !episode.EpisodeNumber.HasValue))
        {
            var old = stored?.Episodes.FirstOrDefault(e => e.ID.ID == episode.Title.Id && e.SeasonNumber == episode.SeasonNumber);
            if (old is not null && old.EpisodeNumber >= SyntheticNumberStart && used.Add((episode.SeasonNumber, old.EpisodeNumber)))
                synthetic.Add(episode.Title.Id, old.EpisodeNumber);
        }
        foreach (var episode in episodes.Where(episode => !episode.EpisodeNumber.HasValue).OrderBy(episode => episode.Title.Id, StringComparer.Ordinal))
        {
            if (synthetic.ContainsKey(episode.Title.Id))
                continue;
            var number = SyntheticNumberStart;
            while (!used.Add((episode.SeasonNumber, number)))
                number = checked(number + 1);
            synthetic.Add(episode.Title.Id, number);
        }
        foreach (var (episodeID, number) in synthetic)
            logger.LogWarning("IMDb episode {EpisodeID} has no episode number; using synthetic number {Number}.", episodeID, number);

        var data = new MetadataSeriesData
        {
            ID = id, Titles = Titles(snapshot, title), Type = AnimeType.TV,
            AirDate = Year(title.StartYear), EndDate = Year(title.EndYear),
            Rating = title.Rating ?? 0, RatingVotes = title.Votes ?? 0, Restricted = title.IsAdult,
            Seasons = seasons,
            Episodes = episodes.Select(episode => new MetadataEpisodeData
            {
                ID = ID(MetadataEntityType.Episode, episode.Title.Id),
                SeasonID = episode.SeasonNumber is { } season ? SeasonID(id.ID, season) : null,
                SeasonNumber = episode.SeasonNumber,
                EpisodeNumber = episode.EpisodeNumber ?? synthetic[episode.Title.Id],
                Type = episode.SeasonNumber == 0 ? EpisodeType.Special : EpisodeType.Episode,
                Titles = Titles(snapshot, episode.Title),
                Runtime = Runtime(episode.Title.RuntimeMinutes) ?? TimeSpan.Zero,
                Rating = episode.Title.Rating ?? 0, RatingVotes = episode.Title.Votes ?? 0
            }).ToList()
        };
        cancellationToken.ThrowIfCancellationRequested();
        seriesStore.SaveSeries(data);
        SaveGenres(id, title);
        return Task.CompletedTask;
    }

    public Task RefreshMovie(MetadataGuid id, MetadataRefreshOptions options, CancellationToken cancellationToken = default)
    {
        ValidateID(id, MetadataEntityType.Movie);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot = index.Read();
        var title = snapshot.GetTitle(id.ID);
        if (title is null || !IsMovie(title))
            throw new InvalidOperationException($"IMDb movie {id.ID} is not present in the index.");
        movieStore.SaveMovie(new MetadataMovieData
        {
            ID = id, Titles = Titles(snapshot, title), Restricted = title.IsAdult,
            Runtime = Runtime(title.RuntimeMinutes), Video = title.Type == "video",
            Rating = title.Rating ?? 0, RatingVotes = title.Votes ?? 0
        });
        SaveGenres(id, title);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<EpisodeMatch>> MatchEpisodes(
        IAnidbAnime anime, IReadOnlyList<IAnidbEpisode> anidbEpisodes, MetadataGuid providerSeriesID,
        MetadataGuid? providerSeasonID = null, IReadOnlyList<IMetadataEpisodeCrossReference>? existing = null,
        bool? considerOtherLinks = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(anime);
        ArgumentNullException.ThrowIfNull(anidbEpisodes);
        ValidateID(providerSeriesID, MetadataEntityType.Series);
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot = index.Read();
        var indexed = snapshot.GetEpisodes(providerSeriesID.ID);
        var series = seriesStore.GetSeries(providerSeriesID)
            ?? throw new InvalidOperationException($"IMDb series {providerSeriesID.ID} must be refreshed before matching episodes.");
        if (providerSeasonID is not null && !series.Seasons.Any(season => season.ID == providerSeasonID))
            throw new ArgumentException("The selected season does not belong to this IMDb series.", nameof(providerSeasonID));
        var numbered = indexed.Where(episode => episode.EpisodeNumber.HasValue)
            .Select(episode => episode.Title.Id).ToHashSet(StringComparer.Ordinal);
        var claimed = considerOtherLinks == true
            ? crossReferences.GetEpisodeLinksInto(series.ID).Where(link => link.AnidbAnimeID != anime.AnidbID && link.ProviderID is not null)
                .Select(link => link.ProviderID!).ToHashSet()
            : [];
        var candidates = series.Episodes.Where(episode => numbered.Contains(episode.ID.ID)
            && (providerSeasonID is null || episode.SeasonID == providerSeasonID || episode.SeasonNumber == 0)
            && !claimed.Contains(episode.ID)).ToList();
        return Task.FromResult(matchingEngine.MatchEpisodes(anidbEpisodes, candidates, existing,
            new EpisodeMatchOptions { Strategy = EpisodeMatchStrategy.DateAndTitleWithinSeasons }));
    }

    public string? GetSiteUrl(IMetadata entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.ID.Source == Source &&
            (entry.ID.EntityType == MetadataEntityType.Series || entry.ID.EntityType == MetadataEntityType.Movie || entry.ID.EntityType == MetadataEntityType.Episode)
            && ImdbIdPattern().IsMatch(entry.ID.ID)
            ? $"https://www.imdb.com/title/{entry.ID.ID}/" : null;
    }

    private static MetadataSeriesSearchResult SeriesResult(ImdbSnapshot snapshot, ImdbTitle title) => new()
    {
        ID = ID(MetadataEntityType.Series, title.Id), Title = title.PrimaryTitle, OriginalTitle = title.OriginalTitle,
        AlternateTitles = snapshot.GetAlternativeTitles(title.Id).Select(alt => alt.Title).Distinct().ToList(),
        FirstAiredAt = Year(title.StartYear), IsRestricted = title.IsAdult,
        UserRating = title.Rating is { } rating ? (decimal)rating : null, UserVotes = title.Votes,
        Genres = Genres(title), EpisodeCount = snapshot.GetEpisodes(title.Id).Count is var count && count > 0 ? count : null
    };

    private static MetadataMovieSearchResult MovieResult(ImdbSnapshot snapshot, ImdbTitle title) => new()
    {
        ID = ID(MetadataEntityType.Movie, title.Id), Title = title.PrimaryTitle, OriginalTitle = title.OriginalTitle,
        AlternateTitles = snapshot.GetAlternativeTitles(title.Id).Select(alt => alt.Title).Distinct().ToList(),
        ReleasedAt = Year(title.StartYear), IsRestricted = title.IsAdult,
        UserRating = title.Rating is { } rating ? (decimal)rating : null, UserVotes = title.Votes,
        Genres = Genres(title), IsStandaloneVideo = title.Type == "video"
    };

    private static IReadOnlyList<ITitle> Titles(ImdbSnapshot snapshot, ImdbTitle title)
    {
        var result = new List<ITitle> { Title(title.PrimaryTitle, null, null, TitleType.Main) };
        if (!string.IsNullOrWhiteSpace(title.OriginalTitle) && title.OriginalTitle != title.PrimaryTitle)
            result.Add(Title(title.OriginalTitle, null, null, TitleType.Synonym));
        foreach (var alt in snapshot.GetAlternativeTitles(title.Id))
            if (!string.IsNullOrWhiteSpace(alt.Title))
                result.Add(Title(alt.Title, alt.Language, alt.Region, TitleType.Synonym));
        return result;
    }

    private static ITitle Title(string value, string? language, string? region, TitleType type)
    {
        var code = string.IsNullOrWhiteSpace(language) ? "unk" : language.ToLowerInvariant();
        return new TitleStub
        {
            Source = ImdbSource.Source, Value = value, Type = type, LanguageCode = code,
            CountryCode = region, Language = code.TryGetTitleLanguage(out var parsed) ? parsed : TitleLanguage.Unknown
        };
    }

    private void SaveGenres(MetadataGuid id, ImdbTitle title)
    {
        var names = Genres(title);
        var tags = names.Select(name => new MetadataTagData
        {
            ID = ID(MetadataEntityType.Tag, $"genre/{name}"), Name = name, Kind = TagKind.Genre
        }).ToList();
        tagStore.SaveTags(tags);
        tagStore.SetTags(id, tags.Select(tag => new MetadataEntryTagData { TagID = tag.ID }));
    }

    private static string[] Genres(ImdbTitle title) => title.Genres?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
    private static bool IsSeries(ImdbTitle title) => title.Type is "tvSeries" or "tvMiniSeries";
    private static bool IsMovie(ImdbTitle title) => title.Type is "movie" or "short" or "tvMovie" or "tvShort" or "tvSpecial" or "tvPilot" or "video";
    private static PartialDateOnly? Year(int? year) => year is >= 1 and <= 9999 ? new PartialDateOnly(year.Value) : null;
    private static TimeSpan? Runtime(int? minutes) => minutes is >= 0 ? TimeSpan.FromMinutes(minutes.Value) : null;
    private static MetadataGuid ID(MetadataEntityType kind, string id) => new(ImdbSource.Source, kind, id);
    private static MetadataGuid SeasonID(string seriesID, int season) => ID(MetadataEntityType.Season, $"{seriesID}/{season.ToString(CultureInfo.InvariantCulture)}");

    private static void ValidateID(MetadataGuid id, MetadataEntityType kind)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (id.Source != ImdbSource.Source || id.EntityType != kind || !ImdbIdPattern().IsMatch(id.ID))
            throw new ArgumentException("Expected an IMDb title ID of the correct kind.", nameof(id));
    }

    [GeneratedRegex(@"^tt[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ImdbIdPattern();
}
