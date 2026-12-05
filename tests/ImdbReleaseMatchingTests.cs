using System.IO.Compression;
using Shoko.Plugin.Imdb.Index;
using Shoko.Plugin.Imdb.Release;
using Xunit;

namespace Shoko.Plugin.Imdb.Tests;

public sealed class ImdbReleaseMatchingTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "shoko-imdb-release-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("[Group] Animated Show - S01E02 [1080p].mkv", "Animated Show", 1, 2, null)]
    [InlineData("Animated.Show.1x02.720p.mkv", "Animated.Show", 1, 2, null)]
    [InlineData("[Group] Animated Show - 02v2 [ABCD1234].mkv", "Animated Show", null, 2, null)]
    [InlineData("Explicit Film (2021) [1080p].mkv", "Explicit Film", null, null, 2021)]
    [InlineData("Explicit.Film.2021.1080p.mkv", "Explicit.Film", null, null, 2021)]
    public void ParsesCommonNames(string name, string title, int? season, int? episode, int? year)
    {
        var parsed = FilenameParser.Parse(name);
        Assert.NotNull(parsed);
        Assert.Equal(title, parsed.Title);
        Assert.Equal(season, parsed.Season);
        Assert.Equal(episode, parsed.Episode);
        Assert.Equal(year, parsed.Year);
    }

    [Theory]
    [InlineData("Animated Show - S01E01E02.mkv")]
    [InlineData("Animated Show - S01E01-E02.mkv")]
    [InlineData("random video.mkv")]
    public void RefusesUnclearNames(string name) => Assert.Null(FilenameParser.Parse(name));

    [Fact]
    public async Task MatchesOnlyUnambiguousNumberedEpisodesAndYearedMovies()
    {
        var index = await BuildAsync();
        using var snapshot = index.Read();

        Assert.Equal(["tt0000012", "tt0000001"], Ids(snapshot, "Animated Show - S01E02.mkv")!);
        Assert.Equal(["tt0000012", "tt0000001"], Ids(snapshot, "Animated Show - 02.mkv")!);
        Assert.Equal(["tt0000020"], Ids(snapshot, "Explicit Film (2021).mkv")!);
        Assert.Null(Ids(snapshot, "Animated Show - S01E09.mkv"));
        Assert.Null(Ids(snapshot, "Animated Show - S02E01.mkv"));
        Assert.Null(Ids(snapshot, "Twin Show - S01E01.mkv"));
        Assert.Null(Ids(snapshot, "Explicit Film.mkv"));
        Assert.Null(Ids(snapshot, "Explicit Film (1999).mkv"));
        Assert.Equal("tt0000001", snapshot.GetEpisodeParentId("tt0000011"));
    }

    private static string[]? Ids(ImdbSnapshot snapshot, string name) =>
        FilenameParser.Parse(name) is { } parsed
            ? ImdbReleaseProvider.Match(snapshot, parsed)?.Select(id => id.ID).ToArray()
            : null;

    private async Task<ImdbIndex> BuildAsync()
    {
        Directory.CreateDirectory(_directory);
        var files = new ImdbDatasetFiles(
            Path.Combine(_directory, "basics.gz"), Path.Combine(_directory, "episodes.gz"),
            Path.Combine(_directory, "ratings.gz"), Path.Combine(_directory, "akas.gz"));
        WriteGzip(files.Basics, """
            tconst	titleType	primaryTitle	originalTitle	isAdult	startYear	endYear	runtimeMinutes	genres
            tt0000001	tvSeries	Animated Show	Animated Show	0	2020	\N	24	Animation
            tt0000002	tvSeries	Twin Show	Twin Show	0	2019	\N	24	Animation
            tt0000003	tvSeries	Twin Show	Twin Show	0	2021	\N	24	Animation
            tt0000011	tvEpisode	One	One	0	2020	\N	24	\N
            tt0000012	tvEpisode	Two	Two	0	2020	\N	24	\N
            tt0000013	tvEpisode	Twin one	Twin one	0	2019	\N	24	\N
            tt0000014	tvEpisode	Twin one	Twin one	0	2021	\N	24	\N
            tt0000020	movie	Explicit Film	Explicit Film	0	2021	\N	90	Animation

            """);
        WriteGzip(files.Episodes, """
            tconst	parentTconst	seasonNumber	episodeNumber
            tt0000011	tt0000001	1	1
            tt0000012	tt0000001	1	2
            tt0000013	tt0000002	1	1
            tt0000014	tt0000003	1	1

            """);
        WriteGzip(files.Ratings, "tconst\taverageRating\tnumVotes\n");
        WriteGzip(files.AlternativeTitles, "titleId\tordering\ttitle\tregion\tlanguage\ttypes\tattributes\tisOriginalTitle\n");
        var path = Path.Combine(_directory, "index.db");
        await new ImdbIndexBuilder().BuildAsync(files, path, ["tt0000020"], TestContext.Current.CancellationToken);
        return new ImdbIndex(path);
    }

    private static void WriteGzip(string path, string content)
    {
        using var stream = new GZipStream(File.Create(path), CompressionLevel.SmallestSize);
        using var writer = new StreamWriter(stream);
        writer.Write(content);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}
