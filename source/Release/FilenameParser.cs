using System.Globalization;
using System.Text.RegularExpressions;

namespace Shoko.Plugin.Imdb.Release;

public sealed record ParsedFilename(string Title, int? Season, int? Episode, int? Year)
{
    /// <summary>The title as written, then with dots read as spaces when that differs.</summary>
    public IReadOnlyList<string> TitleVariants
    {
        get
        {
            var spaced = FilenameParser.CollapseWhitespace(Title.Replace('.', ' ')).Trim(' ', '-');
            return spaced == Title ? [Title] : [Title, spaced];
        }
    }
}

/// <summary>Extracts a title and episode or year from conventional release file names.</summary>
public static partial class FilenameParser
{
    public static ParsedFilename? Parse(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        name = BracketedPattern().Replace(name, " ");
        int? year = null;
        if (ParenthesizedYearPattern().Match(name) is { Success: true } parenthesized)
        {
            year = int.Parse(parenthesized.Groups[1].Value, CultureInfo.InvariantCulture);
            name = name.Remove(parenthesized.Index, parenthesized.Length).Insert(parenthesized.Index, " ");
        }
        name = name.Replace('_', ' ');

        if (MultipleEpisodePattern().IsMatch(name))
            return null;
        var match = SeasonEpisodePattern().Match(name);
        if (!match.Success)
            match = CrossPattern().Match(name);
        if (match.Success)
            return Create(name[..match.Index], int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), year);
        match = AbsolutePattern().Match(name);
        if (match.Success)
            return Create(match.Groups[1].Value, null, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), year);

        if (year is null && BareYearPattern().Match(name) is { Success: true } bare)
        {
            year = int.Parse(bare.Groups[1].Value, CultureInfo.InvariantCulture);
            name = name[..bare.Index];
        }
        return year is null ? null : Create(name, null, null, year);
    }

    internal static string CollapseWhitespace(string value) => WhitespacePattern().Replace(value, " ");

    private static ParsedFilename? Create(string title, int? season, int? episode, int? year)
    {
        title = CollapseWhitespace(title).Trim(' ', '-', '.');
        if (title.Length < 2 || season is 0 || episode is 0)
            return null;
        return new ParsedFilename(title, season, episode, year);
    }

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex BracketedPattern();

    [GeneratedRegex(@"\(((?:19|20)\d{2})\)")]
    private static partial Regex ParenthesizedYearPattern();

    [GeneratedRegex(@"\bS\d{1,2}E\d{1,3}(?:-?E\d{1,3}|-\d{1,3})\b|\b\d{1,2}x\d{2,3}-\d{2,3}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MultipleEpisodePattern();

    [GeneratedRegex(@"\bS(\d{1,2})E(\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeasonEpisodePattern();

    [GeneratedRegex(@"\b(\d{1,2})x(\d{2,3})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CrossPattern();

    [GeneratedRegex(@"^(.+?)\s+-\s+(\d{1,3})(?:v\d+)?(?=\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex AbsolutePattern();

    [GeneratedRegex(@"(?<=[\s.])((?:19|20)\d{2})(?=[\s.]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex BareYearPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();
}
