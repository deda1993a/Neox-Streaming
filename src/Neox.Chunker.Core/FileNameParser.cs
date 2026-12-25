using System.Text.RegularExpressions;

namespace Neox.Chunker.Core;

/// <summary>Guesses the title, series and episode from names such as "Show.Name.S01E02.Pilot.1080p.mkv".</summary>
public static partial class FileNameParser
{
    public static TitleInfo Parse(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file).Replace('_', ' ').Replace('.', ' ');
        var match = EpisodePattern().Match(name);
        if (match.Success && Clean(name[..match.Index]) is { Length: > 0 } series)
        {
            var season = int.Parse(match.Groups["s"].Value);
            var episode = int.Parse(match.Groups["e"].Value);
            var title = Clean(CutNoise(name[(match.Index + match.Length)..]));
            return new TitleInfo
            {
                Series = series,
                Season = season,
                Episode = episode,
                Title = title.Length > 0 ? title : $"Episode {episode}",
            };
        }

        var year = YearPattern().Match(name);
        var movie = Clean(year.Success ? name[..year.Index] : CutNoise(name));
        return new TitleInfo
        {
            Title = movie.Length > 0 ? movie : Path.GetFileNameWithoutExtension(file),
            Year = year.Success ? int.Parse(year.Groups["y"].Value) : null,
        };
    }

    private static string CutNoise(string text)
    {
        var noise = NoisePattern().Match(text);
        return noise.Success ? text[..noise.Index] : text;
    }

    private static string Clean(string text) => SpacePattern().Replace(text, " ").Trim(' ', '-', '(', '[');

    [GeneratedRegex(@"\b(?:s(?<s>\d{1,2})\s?e(?<e>\d{1,3})|(?<s>\d{1,2})x(?<e>\d{2,3}))\b", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodePattern();

    [GeneratedRegex(@"(?<=\S\s*)[\(\[ ](?<y>(?:19|20)\d{2})(?=[\)\] ]|$)")]
    private static partial Regex YearPattern();

    [GeneratedRegex(@"\b(?:\d{3,4}p|4k|uhd|web|web-?dl|webrip|bluray|bdrip|brrip|dvdrip|hdtv|remux|x26[45]|h ?26[45]|hevc|av1)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoisePattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacePattern();
}
