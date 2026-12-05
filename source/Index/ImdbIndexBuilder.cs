using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Shoko.Plugin.Imdb.Index;

/// <summary>Builds a local candidate index from IMDb's non-commercial datasets.</summary>
public sealed class ImdbIndexBuilder
{
    private static readonly string[] BasicsHeader =
        ["tconst", "titleType", "primaryTitle", "originalTitle", "isAdult", "startYear", "endYear", "runtimeMinutes", "genres"];
    private static readonly string[] EpisodesHeader = ["tconst", "parentTconst", "seasonNumber", "episodeNumber"];
    private static readonly string[] RatingsHeader = ["tconst", "averageRating", "numVotes"];
    private static readonly string[] AlternativeTitlesHeader = ["titleId", "ordering", "title", "region", "language", "types", "attributes", "isOriginalTitle"];
    private static readonly HashSet<string> CandidateTypes =
        ["movie", "short", "tvMovie", "tvShort", "tvSpecial", "tvPilot", "video", "tvSeries", "tvMiniSeries"];
    private readonly SemaphoreSlim _buildLock = new(1, 1);

    public async Task<int> BuildAsync(
        ImdbDatasetFiles files,
        string destination,
        IReadOnlyCollection<string> includedTitleIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentNullException.ThrowIfNull(includedTitleIds);

        await _buildLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var fullPath = Path.GetFullPath(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            var temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var missingEpisodes = await BuildDatabaseAsync(files, temporary, includedTitleIds, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, fullPath, overwrite: true);
                return missingEpisodes;
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        finally
        {
            _buildLock.Release();
        }
    }

    private static async Task<int> BuildDatabaseAsync(
        ImdbDatasetFiles files, string path, IReadOnlyCollection<string> includedTitleIds, CancellationToken token)
    {
        var explicitIds = new HashSet<string>(includedTitleIds, StringComparer.Ordinal);
        var titleIds = new HashSet<string>(StringComparer.Ordinal);
        var episodeIds = new HashSet<string>(StringComparer.Ordinal);
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        using (var schema = connection.CreateCommand())
        {
            schema.Transaction = transaction;
            schema.CommandText = """
                CREATE TABLE titles (
                    id TEXT PRIMARY KEY, type TEXT NOT NULL, primary_title TEXT NOT NULL,
                    original_title TEXT, is_adult INTEGER NOT NULL, start_year INTEGER,
                    end_year INTEGER, runtime_minutes INTEGER, genres TEXT
                );
                CREATE TABLE episodes (
                    id TEXT PRIMARY KEY, parent_id TEXT NOT NULL, season_number INTEGER, episode_number INTEGER
                );
                CREATE TABLE ratings (id TEXT PRIMARY KEY, rating REAL NOT NULL, votes INTEGER NOT NULL);
                CREATE TABLE alternative_titles (
                    id TEXT NOT NULL, ordering INTEGER NOT NULL, title TEXT NOT NULL,
                    region TEXT, language TEXT, types TEXT, attributes TEXT, is_original INTEGER,
                    PRIMARY KEY (id, ordering)
                );
                CREATE INDEX episode_parent ON episodes(parent_id);
                CREATE INDEX title_primary ON titles(primary_title COLLATE NOCASE);
                CREATE INDEX title_original ON titles(original_title COLLATE NOCASE);
                CREATE INDEX alternate_title ON alternative_titles(title COLLATE NOCASE);
                """;
            schema.ExecuteNonQuery();
        }

        using (var insert = Command(connection, transaction,
            "INSERT INTO titles VALUES ($id, $type, $primary, $original, $adult, $start, $end, $runtime, $genres)",
            "$id", "$type", "$primary", "$original", "$adult", "$start", "$end", "$runtime", "$genres"))
        using (var reader = new DatasetReader(files.Basics, BasicsHeader))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false) is { } row)
            {
                if (!CandidateTypes.Contains(row[1]) ||
                    (!explicitIds.Contains(row[0]) && !row[8].Split(',').Contains("Animation", StringComparer.Ordinal)))
                    continue;
                InsertTitle(insert, row);
                titleIds.Add(row[0]);
            }
        }

        if (titleIds.Count == 0)
            throw new InvalidDataException("The dataset has no matching title candidates; the index was not replaced.");
        var missingIds = explicitIds.Except(titleIds).Order(StringComparer.Ordinal).ToArray();
        if (missingIds.Length != 0)
            throw new InvalidDataException($"Explicit title IDs not found among supported titles: {string.Join(", ", missingIds)}.");

        using (var insert = Command(connection, transaction,
            "INSERT INTO episodes VALUES ($id, $parent, $season, $number)", "$id", "$parent", "$season", "$number"))
        using (var reader = new DatasetReader(files.Episodes, EpisodesHeader))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false) is { } row)
            {
                if (!titleIds.Contains(row[1]))
                    continue;
                Set(insert, row[0], row[1], Integer(row[2]), Integer(row[3]));
                insert.ExecuteNonQuery();
                episodeIds.Add(row[0]);
            }
        }

        using (var insert = Command(connection, transaction,
            "INSERT INTO titles VALUES ($id, $type, $primary, $original, $adult, $start, $end, $runtime, $genres)",
            "$id", "$type", "$primary", "$original", "$adult", "$start", "$end", "$runtime", "$genres"))
        using (var reader = new DatasetReader(files.Basics, BasicsHeader))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false) is { } row)
            {
                if (!episodeIds.Contains(row[0]))
                    continue;
                InsertTitle(insert, row);
                titleIds.Add(row[0]);
            }
        }

        using var removeMissing = connection.CreateCommand();
        removeMissing.Transaction = transaction;
        removeMissing.CommandText = "DELETE FROM episodes WHERE id NOT IN (SELECT id FROM titles)";
        var missingEpisodes = removeMissing.ExecuteNonQuery();

        using (var insert = Command(connection, transaction,
            "INSERT INTO ratings VALUES ($id, $rating, $votes)", "$id", "$rating", "$votes"))
        using (var reader = new DatasetReader(files.Ratings, RatingsHeader))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false) is { } row)
            {
                if (!titleIds.Contains(row[0]))
                    continue;
                Set(insert, row[0], double.Parse(row[1], CultureInfo.InvariantCulture), int.Parse(row[2], CultureInfo.InvariantCulture));
                insert.ExecuteNonQuery();
            }
        }

        using (var insert = Command(connection, transaction,
            "INSERT INTO alternative_titles VALUES ($id, $ordering, $title, $region, $language, $types, $attributes, $original)",
            "$id", "$ordering", "$title", "$region", "$language", "$types", "$attributes", "$original"))
        using (var reader = new DatasetReader(files.AlternativeTitles, AlternativeTitlesHeader))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false) is { } row)
            {
                if (!titleIds.Contains(row[0]))
                    continue;
                Set(insert, row[0], int.Parse(row[1], CultureInfo.InvariantCulture), row[2],
                    Text(row[3]), Text(row[4]), Text(row[5]), Text(row[6]), Integer(row[7]));
                insert.ExecuteNonQuery();
            }
        }

        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return missingEpisodes;
    }

    private static void InsertTitle(SqliteCommand insert, string[] row)
    {
        Set(insert, row[0], row[1], row[2], Text(row[3]), int.Parse(row[4], CultureInfo.InvariantCulture),
            Integer(row[5]), Integer(row[6]), Integer(row[7]), Text(row[8]));
        insert.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, string sql, params string[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter, DBNull.Value);
        return command;
    }

    private static void Set(SqliteCommand command, params object?[] values)
    {
        for (var index = 0; index < values.Length; index++)
            command.Parameters[index].Value = values[index] ?? DBNull.Value;
    }

    private static string? Text(string value) => value == "\\N" ? null : value;

    private static int? Integer(string value) =>
        value == "\\N" ? null : int.Parse(value, CultureInfo.InvariantCulture);
}
