using Microsoft.Data.Sqlite;

namespace Shoko.Plugin.Imdb.Index;

public sealed record ImdbTitle(
    string Id, string Type, string PrimaryTitle, string? OriginalTitle, bool IsAdult,
    int? StartYear, int? EndYear, int? RuntimeMinutes, string? Genres, double? Rating, int? Votes)
{
    public bool IsSeries => Type is "tvSeries" or "tvMiniSeries";
    public bool IsMovie => Type is "movie" or "short" or "tvMovie" or "tvShort" or "tvSpecial" or "tvPilot" or "video";
}

public sealed record ImdbAlternativeTitle(string Title, string? Region, string? Language);

public sealed record ImdbEpisode(ImdbTitle Title, int? SeasonNumber, int? EpisodeNumber);

public sealed class ImdbIndex(string path)
{
    public string Path { get; } = System.IO.Path.GetFullPath(path);
    public bool Exists => File.Exists(Path);

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    public ImdbSnapshot Read()
    {
        if (!Exists)
            throw new Shoko.Abstractions.Metadata.Providers.MetadataProviderNotConfiguredException(
                ImdbSource.Source, $"IMDb index not found at {Path}. Build an index first.");
        return new ImdbSnapshot(Open());
    }
}

public sealed class ImdbSnapshot : IDisposable
{
    private const string Columns = "t.id, t.type, t.primary_title, t.original_title, t.is_adult, t.start_year, t.end_year, t.runtime_minutes, t.genres, r.rating, r.votes";
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;

    internal ImdbSnapshot(SqliteConnection connection)
    {
        _connection = connection;
        _transaction = connection.BeginTransaction(deferred: true);
    }

    public ImdbTitle? GetTitle(string id)
    {
        using var command = Create($"SELECT {Columns} FROM titles t LEFT JOIN ratings r ON r.id = t.id WHERE t.id = $id");
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTitle(reader) : null;
    }

    public IReadOnlyList<string> GetNonAnimationTitleIds()
    {
        using var command = Create("""
            SELECT id FROM titles
            WHERE type <> 'tvEpisode'
              AND instr(',' || coalesce(genres, '') || ',', ',Animation,') = 0
            """);
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    public IReadOnlyList<ImdbTitle> FindByTitle(string title, bool series, int? year)
    {
        using var command = Create($"""
            SELECT {Columns} FROM titles t LEFT JOIN ratings r ON r.id = t.id
            WHERE ((t.type IN ('tvSeries', 'tvMiniSeries')) = $series)
              AND t.type <> 'tvEpisode' AND ($year IS NULL OR t.start_year = $year)
              AND (t.primary_title = $title COLLATE NOCASE OR t.original_title = $title COLLATE NOCASE
                   OR t.id IN (SELECT id FROM alternative_titles WHERE title = $title COLLATE NOCASE))
            """);
        command.Parameters.AddWithValue("$series", series ? 1 : 0);
        command.Parameters.AddWithValue("$year", (object?)year ?? DBNull.Value);
        command.Parameters.AddWithValue("$title", title);
        using var reader = command.ExecuteReader();
        var results = new List<ImdbTitle>();
        while (reader.Read())
            results.Add(ReadTitle(reader));
        return results;
    }

    public string? GetEpisodeParentId(string episodeId)
    {
        using var command = Create("SELECT parent_id FROM episodes WHERE id = $id");
        command.Parameters.AddWithValue("$id", episodeId);
        return command.ExecuteScalar() as string;
    }

    public IReadOnlyList<ImdbTitle> FindExact(string title, int year, bool series, bool includeAdult)
    {
        using var command = Create($"""
            SELECT {Columns} FROM titles t LEFT JOIN ratings r ON r.id = t.id
            WHERE t.start_year = $year AND ((t.type IN ('tvSeries', 'tvMiniSeries')) = $series)
              AND t.type <> 'tvEpisode' AND ($adult = 1 OR t.is_adult = 0)
              AND (t.primary_title = $title COLLATE NOCASE OR t.original_title = $title COLLATE NOCASE
                   OR t.id IN (SELECT id FROM alternative_titles WHERE title = $title COLLATE NOCASE))
            """);
        command.Parameters.AddWithValue("$year", year);
        command.Parameters.AddWithValue("$series", series ? 1 : 0);
        command.Parameters.AddWithValue("$adult", includeAdult ? 1 : 0);
        command.Parameters.AddWithValue("$title", title);
        using var reader = command.ExecuteReader();
        var results = new List<ImdbTitle>();
        while (reader.Read())
            results.Add(ReadTitle(reader));
        return results;
    }

    public (IReadOnlyList<ImdbTitle> Page, int Total) Search(string query, bool series, bool includeAdult, int? year, int page, int pageSize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (page < 1)
            throw new ArgumentOutOfRangeException(nameof(page), "Page must be positive.");
        if (pageSize is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be between 0 and 100.");

        const string criteria = """
            FROM titles t
            WHERE ((t.type IN ('tvSeries', 'tvMiniSeries')) = $series)
              AND t.type <> 'tvEpisode'
              AND ($adult = 1 OR t.is_adult = 0)
              AND ($year IS NULL OR t.start_year = $year)
              AND (t.id = $id OR t.primary_title LIKE $query ESCAPE '\' OR t.original_title LIKE $query ESCAPE '\'
                   OR t.id IN (SELECT id FROM alternative_titles WHERE title LIKE $query ESCAPE '\'))
            """;
        var escaped = query.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        void SetParameters(SqliteCommand command)
        {
            command.Parameters.AddWithValue("$series", series ? 1 : 0);
            command.Parameters.AddWithValue("$adult", includeAdult ? 1 : 0);
            command.Parameters.AddWithValue("$year", (object?)year ?? DBNull.Value);
            command.Parameters.AddWithValue("$id", query.Trim());
            command.Parameters.AddWithValue("$query", $"%{escaped}%");
        }

        using var count = Create("SELECT count(*) " + criteria);
        SetParameters(count);
        var total = Convert.ToInt32(count.ExecuteScalar());
        if (pageSize == 0)
            return ([], total);
        using var select = Create($"SELECT {Columns} FROM titles t LEFT JOIN ratings r ON r.id = t.id WHERE t.id IN (SELECT t.id {criteria}) ORDER BY t.primary_title COLLATE NOCASE, t.id LIMIT $limit OFFSET $offset");
        SetParameters(select);
        select.Parameters.AddWithValue("$limit", pageSize);
        select.Parameters.AddWithValue("$offset", ((long)page - 1) * pageSize);
        using var reader = select.ExecuteReader();
        var results = new List<ImdbTitle>();
        while (reader.Read())
            results.Add(ReadTitle(reader));
        return (results, total);
    }

    public IReadOnlyList<ImdbAlternativeTitle> GetAlternativeTitles(string id)
    {
        using var command = Create("SELECT title, region, language FROM alternative_titles WHERE id = $id ORDER BY ordering");
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        var results = new List<ImdbAlternativeTitle>();
        while (reader.Read())
            results.Add(new(reader.GetString(0), Text(reader, 1), Text(reader, 2)));
        return results;
    }

    public IReadOnlyList<ImdbEpisode> GetEpisodes(string id)
    {
        using var command = Create($"SELECT {Columns}, e.season_number, e.episode_number FROM episodes e JOIN titles t ON t.id = e.id LEFT JOIN ratings r ON r.id = t.id WHERE e.parent_id = $id ORDER BY e.season_number, e.episode_number, e.id");
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        var results = new List<ImdbEpisode>();
        while (reader.Read())
            results.Add(new(ReadTitle(reader), Integer(reader, 11), Integer(reader, 12)));
        return results;
    }

    private SqliteCommand Create(string sql)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;
        return command;
    }

    private static ImdbTitle ReadTitle(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), Text(reader, 3), reader.GetInt32(4) != 0,
        Integer(reader, 5), Integer(reader, 6), Integer(reader, 7), Text(reader, 8),
        reader.IsDBNull(9) ? null : reader.GetDouble(9), Integer(reader, 10));

    private static string? Text(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static int? Integer(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);

    public void Dispose()
    {
        _transaction.Dispose();
        _connection.Dispose();
    }
}
