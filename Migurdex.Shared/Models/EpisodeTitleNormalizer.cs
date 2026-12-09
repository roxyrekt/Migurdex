using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Migurdex.Shared.Models;

public static partial class EpisodeTitleNormalizer
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex { get; }

    [GeneratedRegex(
        @"^(?:S\d{1,3}\s*E\d{1,4}|(?:\d{1,3}(?:st|nd|rd|th)?\s*\.?\s*(?:Sezon|Season|K[ıi]s[ıi]m|Part)\s*[-–:|•]?\s*)*(?:\d+(?:[.,]\d+)?\s*\.?\s*(?:B[oö]l[uü]m|Episode|Ep\.?|Film)|(?:B[oö]l[uü]m|Episode|Ep\.?|Film)\s*\d+(?:[.,]\d+)?))\s*[-–:|•]+\s*(?<rest>.+)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex LeadingEpisodePrefixRegex { get; }

    [GeneratedRegex(
        @"^(?:S\d{1,3}(?:\s*E\d{1,4})?|(?:\d{1,3}(?:st|nd|rd|th)?\s*\.?\s*(?:Sezon|Season|K[ıi]s[ıi]m|Part)\s*[-–:|•]?\s*)*(?:\d+(?:[.,]\d+)?\s*\.?\s*(?:B[oö]l[uü]m|Episode|Ep\.?|Film)|(?:B[oö]l[uü]m|Episode|Ep\.?|Film)\s*\d+(?:[.,]\d+)?)(?:\s*[-–:|•]?\s*(?:Final|[iİıI]zle|OVA|OAD|Special|Part\s*\d+|K[ıi]s[ıi]m\s*\d+|T[uü]rk[cç]e(?:\s*(?:Altyaz[ıi]l[ıi]|Dublaj))?))*)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex GenericEpisodeOnlyRegex { get; }

    [GeneratedRegex(@"^#?(?<num>\d+(?:[.,]\d+)?)\.?$")]
    private static partial Regex BareNumberRegex { get; }

    [GeneratedRegex(
        @"^(?:(?:\d{1,3}(?:st|nd|rd|th)?\s*\.?\s*(?:Sezon|Season|K[ıi]s[ıi]m|Part))|(?:\d+(?:[.,]\d+)?\s*\.?\s*(?:B[oö]l[uü]m|Episode|Ep\.?|Film))|(?:(?:B[oö]l[uü]m|Episode|Ep\.?|Film)\s*\d+)|(?:S\d{1,3}\s*E\d{1,4}))\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex SeasonOrEpisodeStartRegex { get; }

    [GeneratedRegex(
        @"^(?:B[oö]l[uü]m|Episode|Ep\.?|Film|Movie|Special|OVA|OAD)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex StandaloneGenericWordRegex { get; }

    public static string? Normalize(
        string?              rawTitle,
        double               episodeNumber = 0,
        IEnumerable<string>? animeTitles   = null)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return null;
        }

        var candidate = WhitespaceRegex.Replace(rawTitle.Trim(), " ");
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        var titleList = CollectNormalizedTitles(animeTitles);

        if (MatchesAnyAnimeTitle(candidate, titleList))
        {
            return null;
        }

        candidate = StripAnimeTitlePrefix(candidate, titleList);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        for (var i = 0; i < 2; i++)
        {
            var prefixMatch = LeadingEpisodePrefixRegex.Match(candidate);
            if (!prefixMatch.Success)
            {
                break;
            }

            var rest = prefixMatch.Groups["rest"].Value.Trim();
            if (string.IsNullOrWhiteSpace(rest))
            {
                return null;
            }

            candidate = rest;
        }

        candidate = candidate.Trim(' ', '-', '–', ':', '|', '•');
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        if (IsGenericTitle(candidate, episodeNumber, titleList))
        {
            return null;
        }

        return candidate;
    }

    private static bool IsGenericTitle(
        string                      candidate,
        double                      episodeNumber,
        IReadOnlyList<TitleVariant> titleList)
    {
        if (StandaloneGenericWordRegex.IsMatch(candidate))
        {
            return true;
        }

        if (GenericEpisodeOnlyRegex.IsMatch(candidate))
        {
            return true;
        }

        if (MatchesAnyAnimeTitle(candidate, titleList))
        {
            return true;
        }

        var bareMatch = BareNumberRegex.Match(candidate);
        if (bareMatch.Success)
        {
            var rawNum = bareMatch.Groups["num"].Value.Replace(',', '.');
            if (double.TryParse(rawNum, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed))
            {
                if (episodeNumber > 0 && Math.Abs(parsed - episodeNumber) < 0.0001)
                {
                    return true;
                }

                // Exact match covers any episode number (e.g., 1071, 2500) without an upper cap;
                // fallback below 1800 catches season-split/offset placeholders while leaving year titles like "1984" intact.
                if (parsed is >= 0 and < 1800)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string StripAnimeTitlePrefix(string candidate, IReadOnlyList<TitleVariant> titleList)
    {
        if (titleList.Count == 0)
        {
            return candidate;
        }

        // Longest anime title first so more specific entries match before shorter root names.
        foreach (var variant in titleList)
        {
            if (TryStripPrefix(candidate, variant.Raw, out var remainder)
                && IsFollowedBySeasonOrEpisode(remainder))
            {
                return remainder;
            }
        }

        // Fuzzy fallback: e.g. "Frieren 1. Bölüm" when anime title is "Sousou no Frieren",
        // or punctuation differences ("Frieren Beyond Journeys End 1. Bölüm").
        var markerMatch = FindTrailingSeasonOrEpisodeTail(candidate);
        if (markerMatch.HasValue)
        {
            var prefix    = candidate[..markerMatch.Value].Trim(' ', '-', '–', ':', '|', '•');
            var normPrefix = FoldComparisonKey(prefix);
            if (!string.IsNullOrEmpty(normPrefix))
            {
                foreach (var variant in titleList)
                {
                    if (variant.Folded == normPrefix
                        || (normPrefix.Length >= 4 && variant.Folded.Contains(normPrefix, StringComparison.Ordinal))
                        || (variant.Folded.Length >= 4 && normPrefix.Contains(variant.Folded, StringComparison.Ordinal)))
                    {
                        return candidate[markerMatch.Value..].TrimStart(' ', '-', '–', ':', '|', '•');
                    }
                }
            }
        }

        return candidate;
    }

    private static int? FindTrailingSeasonOrEpisodeTail(string text)
    {
        for (var i = 1; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i - 1]) && text[i - 1] is not ('-' or '–' or ':' or '|' or '•'))
            {
                continue;
            }

            if (SeasonOrEpisodeStartRegex.IsMatch(text[i..]))
            {
                return i;
            }
        }

        return null;
    }

    private static bool TryStripPrefix(string input, string prefix, out string remainder)
    {
        if (input.Length > prefix.Length
            && input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var next = input[prefix.Length];
            if (char.IsWhiteSpace(next) || next is '-' or '–' or ':' or '|' or '•')
            {
                remainder = input[prefix.Length..].TrimStart(' ', '-', '–', ':', '|', '•');
                return true;
            }
        }

        remainder = input;
        return false;
    }

    private static bool IsFollowedBySeasonOrEpisode(string remainder)
    {
        return string.IsNullOrWhiteSpace(remainder)
               || SeasonOrEpisodeStartRegex.IsMatch(remainder);
    }

    private static bool MatchesAnyAnimeTitle(string candidate, IReadOnlyList<TitleVariant> titleList)
    {
        if (titleList.Count == 0)
        {
            return false;
        }

        var folded = FoldComparisonKey(candidate);
        if (string.IsNullOrEmpty(folded))
        {
            return false;
        }

        foreach (var variant in titleList)
        {
            if (string.Equals(folded, variant.Folded, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<TitleVariant> CollectNormalizedTitles(IEnumerable<string>? animeTitles)
    {
        if (animeTitles is null)
        {
            return [];
        }

        var list = new List<TitleVariant>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in animeTitles)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var collapsed = WhitespaceRegex.Replace(raw.Trim(), " ");
            if (seen.Add(collapsed))
            {
                var folded = FoldComparisonKey(collapsed);
                if (!string.IsNullOrEmpty(folded))
                {
                    list.Add(new TitleVariant(collapsed, folded));
                }
            }
        }

        list.Sort((a, b) => b.Raw.Length.CompareTo(a.Raw.Length));
        return list;
    }

    private static string FoldComparisonKey(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            var folded = ch switch
            {
                'İ' or 'ı' => 'i',
                'Ş' or 'ş' => 's',
                'Ğ' or 'ğ' => 'g',
                'Ü' or 'ü' => 'u',
                'Ö' or 'ö' => 'o',
                'Ç' or 'ç' => 'c',
                _          => char.ToLowerInvariant(ch)
            };

            if (char.IsLetterOrDigit(folded))
            {
                sb.Append(folded);
            }
        }

        return sb.ToString();
    }

    private readonly record struct TitleVariant(string Raw, string Folded);
}
