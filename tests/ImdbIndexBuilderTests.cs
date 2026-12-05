using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Matching;
using Shoko.Abstractions.Metadata.Providers;
using Shoko.Abstractions.Metadata.Search;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Storage;
using Shoko.Plugin.Imdb.Index;
using Xunit;

namespace Shoko.Plugin.Imdb.Tests;

public sealed class ImdbIndexBuilderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "shoko-imdb-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task IndexesAnimationExplicitIdsAndTheirEpisodesWithoutInventingNumbers()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        await new ImdbIndexBuilder().BuildAsync(files, path, ["tt0000002"], TestContext.Current.CancellationToken);

        using var connection = Open(path);
        Assert.Equal("tt0000001,tt0000002,tt0000004", Scalar<string>(connection, "SELECT group_concat(id, ',') FROM (SELECT id FROM titles ORDER BY id)"));
        Assert.Equal(1L, Scalar<long>(connection, "SELECT count(*) FROM episodes WHERE id = 'tt0000004' AND parent_id = 'tt0000001' AND season_number IS NULL AND episode_number IS NULL"));
        Assert.Equal(8.5, Scalar<double>(connection, "SELECT rating FROM ratings WHERE id = 'tt0000004'"));
        Assert.Equal("Alternate name", Scalar<string>(connection, "SELECT title FROM alternative_titles WHERE id = 'tt0000001' AND region = 'JP'"));
        Assert.Equal(0L, Scalar<long>(connection, "SELECT count(*) FROM alternative_titles WHERE id = 'tt0000003'"));
    }

    [Fact]
    public async Task FailedImportKeepsPreviousIndex()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        var builder = new ImdbIndexBuilder();
        await builder.BuildAsync(files, path, [], TestContext.Current.CancellationToken);
        WriteGzip(files.Episodes, "unexpected\theader\n");

        await Assert.ThrowsAsync<InvalidDataException>(() => builder.BuildAsync(files, path, [], TestContext.Current.CancellationToken));

        using var connection = Open(path);
        Assert.Equal(1L, Scalar<long>(connection, "SELECT count(*) FROM episodes"));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task SkipsEpisodeReferencesMissingTitleDetails()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        var builder = new ImdbIndexBuilder();
        WriteGzip(files.Episodes, """
            tconst	parentTconst	seasonNumber	episodeNumber
            tt0000004	tt0000001	\N	\N
            tt9999999	tt0000001	1	1

            """);

        var missingEpisodes = await builder.BuildAsync(files, path, [], TestContext.Current.CancellationToken);

        Assert.Equal(1, missingEpisodes);
        using var connection = Open(path);
        Assert.Equal("tt0000004", Scalar<string>(connection, "SELECT id FROM episodes"));
        Assert.Equal(1L, Scalar<long>(connection, "SELECT count(*) FROM episodes"));
    }

    [Fact]
    public async Task EmptyCandidateDatasetDoesNotReplacePreviousIndex()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        var builder = new ImdbIndexBuilder();
        await builder.BuildAsync(files, path, [], TestContext.Current.CancellationToken);
        WriteGzip(files.Basics, """
            tconst	titleType	primaryTitle	originalTitle	isAdult	startYear	endYear	runtimeMinutes	genres

            """);

        await Assert.ThrowsAsync<InvalidDataException>(() => builder.BuildAsync(files, path, [], TestContext.Current.CancellationToken));

        using var connection = Open(path);
        Assert.Equal(1L, Scalar<long>(connection, "SELECT count(*) FROM episodes"));
    }

    [Fact]
    public async Task ExplicitIdMissingFromDatasetDoesNotReplacePreviousIndex()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        var builder = new ImdbIndexBuilder();
        await builder.BuildAsync(files, path, [], TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            builder.BuildAsync(files, path, ["tt9999999"], TestContext.Current.CancellationToken));

        Assert.Contains("tt9999999", error.Message);
        using var connection = Open(path);
        Assert.Equal(1L, Scalar<long>(connection, "SELECT count(*) FROM episodes"));
    }

    [Fact]
    public async Task ReaderKeepsItsSnapshotWhenAnIndexIsReplaced()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        var builder = new ImdbIndexBuilder();
        await builder.BuildAsync(files, path, [], TestContext.Current.CancellationToken);
        using var previous = new ImdbIndex(path).Read();
        Assert.Equal("Animated show", previous.GetTitle("tt0000001")?.PrimaryTitle);
        WriteGzip(files.Basics, """
            tconst	titleType	primaryTitle	originalTitle	isAdult	startYear	endYear	runtimeMinutes	genres
            tt0000001	tvSeries	New title	Original name	0	2020	\N	24	Animation,Action
            tt0000004	tvEpisode	Episode name	Episode name	0	2020	\N	24	\N

            """);

        await builder.BuildAsync(files, path, [], TestContext.Current.CancellationToken);

        Assert.Equal("Animated show", previous.GetTitle("tt0000001")?.PrimaryTitle);
        using var current = new ImdbIndex(path).Read();
        Assert.Equal("New title", current.GetTitle("tt0000001")?.PrimaryTitle);
    }

    [Fact]
    public async Task ProviderSearchesAlternativesAndRefreshesSeriesAndMovie()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        await new ImdbIndexBuilder().BuildAsync(files, path, ["tt0000002"], TestContext.Current.CancellationToken);
        var seriesStore = new Mock<IMetadataSeriesStore>();
        var movieStore = new Mock<IMetadataMovieStore>();
        var tagStore = new Mock<IMetadataTagStore>();
        MetadataSeriesData? savedSeries = null;
        MetadataMovieData? savedMovie = null;
        seriesStore.Setup(store => store.SaveSeries(It.IsAny<MetadataSeriesData>()))
            .Callback<MetadataSeriesData>(data => savedSeries = data).Returns(1);
        movieStore.Setup(store => store.SaveMovie(It.IsAny<MetadataMovieData>()))
            .Callback<MetadataMovieData>(data => savedMovie = data).Returns(1);
        var provider = Provider(path, seriesStore, movieStore, tagStore);

        var (shows, count) = await provider.SearchSeries(new MetadataSearchOptions { Query = "Alternate name" }, TestContext.Current.CancellationToken);
        Assert.Equal(1, count);
        var show = Assert.Single(shows);
        Assert.Equal("tt0000001", show.ID.ID);
        Assert.Equal(2020, show.FirstAiredAt?.Year);
        var (emptyPage, totalOnly) = await provider.SearchSeries(
            new MetadataSearchOptions { Query = "Animated", PageSize = 0 }, TestContext.Current.CancellationToken);
        Assert.Empty(emptyPage);
        Assert.Equal(1, totalOnly);
        var (movies, movieCount) = await provider.SearchMovies(new MetadataSearchOptions { Query = "Explicit" }, TestContext.Current.CancellationToken);
        Assert.Equal(1, movieCount);
        await provider.RefreshSeries(show.ID, new(), TestContext.Current.CancellationToken);
        await provider.RefreshMovie(Assert.Single(movies).ID, new(), TestContext.Current.CancellationToken);

        var episode = Assert.Single(Assert.IsType<MetadataSeriesData>(savedSeries).Episodes);
        Assert.Equal(1_000_000_000, episode.EpisodeNumber);
        Assert.Null(episode.SeasonID);
        Assert.Equal(8.5, episode.Rating);
        Assert.Equal("Explicit film", Assert.Single(Assert.IsType<MetadataMovieData>(savedMovie).Titles).Value);
        tagStore.Verify(store => store.SetTags(show.ID, It.IsAny<IEnumerable<MetadataEntryTagData>>()), Times.Once);
    }

    [Fact]
    public async Task ProviderDoesNotRemoveMissingStoredEpisodes()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        await new ImdbIndexBuilder().BuildAsync(files, path, [], TestContext.Current.CancellationToken);
        var id = new MetadataGuid(ImdbSource.Source, MetadataEntityType.Series, "tt0000001");
        var missingEpisode = new Mock<IEpisode>();
        missingEpisode.SetupGet(episode => episode.ID).Returns(new MetadataGuid(ImdbSource.Source, MetadataEntityType.Episode, "tt9999999"));
        var storedSeries = new Mock<ISeries>();
        storedSeries.SetupGet(series => series.Episodes).Returns([missingEpisode.Object]);
        var seriesStore = new Mock<IMetadataSeriesStore>();
        seriesStore.Setup(store => store.GetSeries(id)).Returns(storedSeries.Object);
        var provider = Provider(path, seriesStore);

        await Assert.ThrowsAsync<InvalidDataException>(() => provider.RefreshSeries(id, new(), TestContext.Current.CancellationToken));
        seriesStore.Verify(store => store.SaveSeries(It.IsAny<MetadataSeriesData>()), Times.Never);
    }

    [Fact]
    public async Task SyntheticNumbersAreKeptAndExcludedFromAutomaticEpisodeMatches()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        await new ImdbIndexBuilder().BuildAsync(files, path, [], TestContext.Current.CancellationToken);
        var id = new MetadataGuid(ImdbSource.Source, MetadataEntityType.Series, "tt0000001");
        var episode = new Mock<IEpisode>();
        episode.SetupGet(item => item.ID).Returns(new MetadataGuid(ImdbSource.Source, MetadataEntityType.Episode, "tt0000004"));
        episode.SetupGet(item => item.EpisodeNumber).Returns(1_000_000_012);
        var series = new Mock<ISeries>();
        series.SetupGet(item => item.ID).Returns(id);
        series.SetupGet(item => item.Episodes).Returns([episode.Object]);
        series.SetupGet(item => item.Seasons).Returns([]);
        var seriesStore = new Mock<IMetadataSeriesStore>();
        seriesStore.Setup(store => store.GetSeries(id)).Returns(series.Object);
        MetadataSeriesData? saved = null;
        seriesStore.Setup(store => store.SaveSeries(It.IsAny<MetadataSeriesData>()))
            .Callback<MetadataSeriesData>(data => saved = data).Returns(1);
        var matcher = new Mock<IMetadataMatchingEngine>();
        matcher.Setup(engine => engine.MatchEpisodes(It.IsAny<IReadOnlyList<IAnidbEpisode>>(), It.IsAny<IReadOnlyList<IEpisode>>(),
            It.IsAny<IReadOnlyList<IMetadataEpisodeCrossReference>?>(), It.IsAny<EpisodeMatchOptions?>())).Returns([]);
        var provider = Provider(path, seriesStore, matcher: matcher);

        await provider.RefreshSeries(id, new(), TestContext.Current.CancellationToken);
        await provider.MatchEpisodes(Mock.Of<IAnidbAnime>(), [], id, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1_000_000_012, Assert.Single(Assert.IsType<MetadataSeriesData>(saved).Episodes).EpisodeNumber);
        matcher.Verify(engine => engine.MatchEpisodes(It.IsAny<IReadOnlyList<IAnidbEpisode>>(),
            It.Is<IReadOnlyList<IEpisode>>(episodes => episodes.Count == 0),
            It.IsAny<IReadOnlyList<IMetadataEpisodeCrossReference>?>(), It.IsAny<EpisodeMatchOptions?>()), Times.Once);
    }

    [Fact]
    public async Task AutomaticUpdatePreservesExplicitIdsAndUsesIndexTimeForSchedule()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        await new ImdbIndexBuilder().BuildAsync(files, path, ["tt0000002"], TestContext.Current.CancellationToken);
        var index = new ImdbIndex(path);
        var old = DateTime.UtcNow.AddDays(-8);
        File.SetLastWriteTimeUtc(path, old);
        Assert.True(ImdbDatasetUpdater.IsDue(index, DateTimeOffset.UtcNow, TimeSpan.FromDays(7)));
        using var client = DatasetClient(files);

        await new ImdbDatasetUpdater(index, Mock.Of<IMetadataService>(), client).UpdateAsync(TestContext.Current.CancellationToken);

        using var snapshot = index.Read();
        Assert.NotNull(snapshot.GetTitle("tt0000002"));
        Assert.False(ImdbDatasetUpdater.IsDue(index, DateTimeOffset.UtcNow, TimeSpan.FromDays(7)));
        Assert.True(ImdbDatasetUpdater.NextDelay(index, DateTimeOffset.UtcNow, TimeSpan.FromDays(7)) > TimeSpan.FromDays(6));
        Assert.Empty(Directory.GetDirectories(_directory, ".imdb-download-*"));
    }

    [Fact]
    public async Task AutomaticUpdateReportsEpisodesMissingTitleDetails()
    {
        var files = CreateDatasets();
        WriteGzip(files.Episodes, """
            tconst	parentTconst	seasonNumber	episodeNumber
            tt0000004	tt0000001	\N	\N
            tt9999999	tt0000001	1	1

            """);
        var index = new ImdbIndex(Path.Combine(_directory, "index.db"));
        using var client = DatasetClient(files);

        var missingEpisodes = await new ImdbDatasetUpdater(index, Mock.Of<IMetadataService>(), client)
            .UpdateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, missingEpisodes);
        using var snapshot = index.Read();
        Assert.Single(snapshot.GetEpisodes("tt0000001"));
    }

    [Fact]
    public async Task DownloadFailureAndCancellationPreservePreviousIndex()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        await new ImdbIndexBuilder().BuildAsync(files, path, ["tt0000002"], TestContext.Current.CancellationToken);
        var index = new ImdbIndex(path);
        using var client = DatasetClient(files, fail: true);
        var updater = new ImdbDatasetUpdater(index, Mock.Of<IMetadataService>(), client);

        await Assert.ThrowsAsync<HttpRequestException>(() => updater.UpdateAsync(TestContext.Current.CancellationToken));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updater.UpdateAsync(cancelled.Token));

        using var snapshot = index.Read();
        Assert.NotNull(snapshot.GetTitle("tt0000002"));
        Assert.Empty(Directory.GetDirectories(_directory, ".imdb-download-*"));
    }

    [Fact]
    public async Task AutomaticUpdateKeepsStoredTitlesEvenWhenMissingFromPreviousIndex()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        await new ImdbIndexBuilder().BuildAsync(files, path, [], TestContext.Current.CancellationToken);
        var movie = new Mock<IMovie>();
        movie.SetupGet(item => item.ID).Returns(new MetadataGuid(ImdbSource.Source, MetadataEntityType.Movie, "tt0000002"));
        var metadata = new Mock<IMetadataService>();
        metadata.Setup(service => service.GetAllMoviesForSource(ImdbSource.Source)).Returns([movie.Object]);
        using var client = DatasetClient(files);

        await new ImdbDatasetUpdater(new ImdbIndex(path), metadata.Object, client).UpdateAsync(TestContext.Current.CancellationToken);

        using var snapshot = new ImdbIndex(path).Read();
        Assert.NotNull(snapshot.GetTitle("tt0000002"));
    }

    [Fact]
    public async Task AutoLinkRequiresUniqueExactTitleAndYear()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        await new ImdbIndexBuilder().BuildAsync(files, path, ["tt0000002"], TestContext.Current.CancellationToken);
        var anime = new Mock<IAnidbAnime>();
        anime.SetupGet(item => item.AnidbID).Returns(42);
        anime.SetupGet(item => item.Type).Returns(AnimeType.TV);
        anime.SetupGet(item => item.CrossSourceIDs).Returns([]);
        anime.SetupGet(item => item.AirDate).Returns(new PartialDateOnly(2020));
        var title = new Mock<ITitle>();
        title.SetupGet(item => item.Value).Returns("Animated show");
        anime.SetupGet(item => item.Titles).Returns([title.Object]);
        var metadata = new Mock<IMetadataService>();
        metadata.Setup(service => service.GetSeries(It.IsAny<MetadataGuid>())).Returns(anime.Object);
        var linking = new Mock<IMetadataLinkingService>();
        linking.Setup(service => service.GetCrossSourceHints(ImdbSource.Source, 42)).Returns([]);
        var manager = new Mock<IMetadataProviderManager>();
        manager.SetupGet(item => item.MetadataProviders).Returns([]);
        var provider = Provider(path, metadata: metadata, linking: linking, manager: manager);

        Assert.Equal("tt0000001", Assert.Single(await provider.FindAutoLinks(42, TestContext.Current.CancellationToken)).ID.ID);
        anime.SetupGet(item => item.Restricted).Returns(true);
        Assert.Empty(await provider.FindAutoLinks(42, TestContext.Current.CancellationToken));
        anime.SetupGet(item => item.Restricted).Returns(false);
        anime.SetupGet(item => item.AirDate).Returns(new PartialDateOnly(2019));
        Assert.Empty(await provider.FindAutoLinks(42, TestContext.Current.CancellationToken));
        anime.SetupGet(item => item.AirDate).Returns(new PartialDateOnly(2020));
        anime.SetupGet(item => item.Type).Returns(AnimeType.Movie);
        Assert.Empty(await provider.FindAutoLinks(42, TestContext.Current.CancellationToken));
        anime.SetupGet(item => item.Type).Returns(AnimeType.TV);

        WriteGzip(files.Basics, """
            tconst	titleType	primaryTitle	originalTitle	isAdult	startYear	endYear	runtimeMinutes	genres
            tt0000001	tvSeries	Animated show	Original name	0	2020	\N	24	Animation
            tt0000005	tvSeries	Animated show	Animated show	0	2020	\N	24	Animation
            tt0000004	tvEpisode	Episode name	Episode name	0	2020	\N	24	\N

            """);
        await new ImdbIndexBuilder().BuildAsync(files, path, [], TestContext.Current.CancellationToken);
        Assert.Empty(await provider.FindAutoLinks(42, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AutoLinkFindsMoviesAndPrefersUnambiguousCrossSourceHint()
    {
        var files = CreateDatasets();
        var path = Path.Combine(_directory, "index.db");
        await new ImdbIndexBuilder().BuildAsync(files, path, ["tt0000002"], TestContext.Current.CancellationToken);
        var anime = new Mock<IAnidbAnime>();
        anime.SetupGet(item => item.Type).Returns(AnimeType.Movie);
        anime.SetupGet(item => item.CrossSourceIDs).Returns([]);
        anime.SetupGet(item => item.AirDate).Returns(new PartialDateOnly(2021));
        var title = new Mock<ITitle>();
        title.SetupGet(item => item.Value).Returns("Explicit film");
        anime.SetupGet(item => item.Titles).Returns([title.Object]);
        var metadata = new Mock<IMetadataService>();
        metadata.Setup(service => service.GetSeries(It.IsAny<MetadataGuid>())).Returns(anime.Object);
        var linking = new Mock<IMetadataLinkingService>();
        linking.Setup(service => service.GetCrossSourceHints(ImdbSource.Source, 42)).Returns([]);
        var provider = Provider(path, metadata: metadata, linking: linking);
        var movie = Assert.Single(await provider.FindAutoLinks(42, TestContext.Current.CancellationToken));
        Assert.Equal("tt0000002", movie.ID.ID);
        Assert.Equal(MetadataAutoLinkOrigin.Search, movie.Origin);

        var hint = new MetadataAutoLinkHint
        {
            ID = new MetadataGuid(ImdbSource.Source, MetadataEntityType.Series, "tt0000001"),
            AnidbAnimeID = 42, NamedBy = []
        };
        linking.Setup(service => service.GetCrossSourceHints(ImdbSource.Source, 42)).Returns([hint]);
        var linked = Assert.Single(await provider.FindAutoLinks(42, TestContext.Current.CancellationToken));
        Assert.Equal("tt0000001", linked.ID.ID);
        Assert.Equal(MetadataAutoLinkOrigin.CrossSourceLink, linked.Origin);
        anime.SetupGet(item => item.CrossSourceIDs).Returns([movie.ID]);
        Assert.Empty(await provider.FindAutoLinks(42, TestContext.Current.CancellationToken));
    }

    private static ImdbMetadataProvider Provider(
        string path, Mock<IMetadataSeriesStore>? series = null, Mock<IMetadataMovieStore>? movies = null,
        Mock<IMetadataTagStore>? tags = null, Mock<IMetadataMatchingEngine>? matcher = null,
        Mock<IMetadataService>? metadata = null, Mock<IMetadataLinkingService>? linking = null,
        Mock<IMetadataProviderManager>? manager = null) =>
        new(new ImdbIndex(path), (series ?? new()).Object, (movies ?? new()).Object, (tags ?? new()).Object,
            new Mock<IMetadataCrossReferenceStore>().Object, (matcher ?? new()).Object,
            (metadata ?? new()).Object, (linking ?? new()).Object,
            (manager ?? new()).Object,
            NullLogger<ImdbMetadataProvider>.Instance);

    private static HttpClient DatasetClient(ImdbDatasetFiles files, bool fail = false) => new(new DatasetHandler(files, fail));

    private sealed class DatasetHandler(ImdbDatasetFiles files, bool fail) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fail)
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
            var path = Path.GetFileName(request.RequestUri!.AbsolutePath) switch
            {
                "title.basics.tsv.gz" => files.Basics,
                "title.episode.tsv.gz" => files.Episodes,
                "title.ratings.tsv.gz" => files.Ratings,
                "title.akas.tsv.gz" => files.AlternativeTitles,
                _ => throw new InvalidOperationException("Unexpected dataset request.")
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(File.ReadAllBytes(path))
            });
        }
    }

    private ImdbDatasetFiles CreateDatasets()
    {
        Directory.CreateDirectory(_directory);
        var files = new ImdbDatasetFiles(
            Path.Combine(_directory, "basics.gz"),
            Path.Combine(_directory, "episodes.gz"),
            Path.Combine(_directory, "ratings.gz"),
            Path.Combine(_directory, "akas.gz"));
        WriteGzip(files.Basics, """
            tconst	titleType	primaryTitle	originalTitle	isAdult	startYear	endYear	runtimeMinutes	genres
            tt0000001	tvSeries	Animated show	Original name	0	2020	\N	24	Animation,Action
            tt0000002	movie	Explicit film	Explicit film	0	2021	\N	90	Drama
            tt0000003	movie	Other film	Other film	0	2022	\N	90	Drama
            tt0000004	tvEpisode	Episode name	Episode name	0	2020	\N	24	\N

            """);
        WriteGzip(files.Episodes, """
            tconst	parentTconst	seasonNumber	episodeNumber
            tt0000004	tt0000001	\N	\N

            """);
        WriteGzip(files.Ratings, """
            tconst	averageRating	numVotes
            tt0000004	8.5	42
            tt0000003	7.0	11

            """);
        WriteGzip(files.AlternativeTitles, """
            titleId	ordering	title	region	language	types	attributes	isOriginalTitle
            tt0000001	1	Alternate name	JP	ja	\N	\N	0
            tt0000003	1	Other alternative	US	en	\N	\N	0

            """);
        return files;
    }

    private static void WriteGzip(string path, string content)
    {
        using var stream = File.Create(path);
        using var gzip = new GZipStream(stream, CompressionMode.Compress);
        using var writer = new StreamWriter(gzip);
        writer.Write(content);
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static T Scalar<T>(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)command.ExecuteScalar()!;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
