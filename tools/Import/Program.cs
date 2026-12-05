using System.Text.RegularExpressions;
using Shoko.Plugin.Imdb.Index;

if (args.Length is < 2 or > 3)
{
    Console.Error.WriteLine("Usage: Shoko.Plugin.Imdb.Import <dataset-directory> <index-file> [title-ids-file]");
    return 2;
}

var directory = Path.GetFullPath(args[0]);
var files = new ImdbDatasetFiles(
    Path.Combine(directory, "title.basics.tsv.gz"),
    Path.Combine(directory, "title.episode.tsv.gz"),
    Path.Combine(directory, "title.ratings.tsv.gz"),
    Path.Combine(directory, "title.akas.tsv.gz"));
var ids = args.Length == 3
    ? (await File.ReadAllLinesAsync(args[2])).Select(line => line.Trim())
        .Where(line => line.Length > 0 && !line.StartsWith('#')).Distinct(StringComparer.Ordinal).ToArray()
    : [];
foreach (var id in ids)
{
    if (!Regex.IsMatch(id, @"^tt[0-9]+$", RegexOptions.CultureInvariant))
        throw new InvalidDataException($"Invalid IMDb title ID: {id}");
}

Console.WriteLine("Building IMDb index. This can take a while for the full datasets.");
var missingEpisodes = await new ImdbIndexBuilder().BuildAsync(files, args[1], ids);
if (missingEpisodes > 0)
    Console.Error.WriteLine($"Skipped {missingEpisodes} IMDb episodes missing from title.basics.");
Console.WriteLine($"IMDb index written to {Path.GetFullPath(args[1])}.");
return 0;
