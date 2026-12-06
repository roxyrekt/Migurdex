using Microsoft.Extensions.Logging;
using Migurdex.Shared.Enums;
using Migurdex.Shared.Interfaces;
using Migurdex.Shared.Models;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Migurdex.Plugins.Anizume;

public partial class AnizumeProvider : IAnimeProvider
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/135.0.0.0 Safari/537.36";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient               _httpClient;
    private readonly ILogger<AnizumeProvider> _logger;

    public AnizumeProvider(ISharedBridge bridge, ILogger<AnizumeProvider> logger)
    {
        _logger = logger;

        _httpClient = bridge.CreateHttpClient(o =>
        {
            o.UseCookies        = false;
            o.AllowAutoRedirect = true;
        });

        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", $"{BaseUrl}/");
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language",
                                                                  "tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");
    }

    public string               Name         => "Anizume";
    public string               BaseUrl      => "https://www.anizume.com";
    public ProviderType         Type         => ProviderType.Anime;
    public ProviderCapabilities Capabilities => ProviderCapabilities.Search | ProviderCapabilities.Fansubs;

    public async Task<List<SearchResult>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var trimmed = query.Trim();
        if (trimmed.Length < 2)
        {
            return [];
        }

        var url = $"{BaseUrl}/arama?q={Uri.EscapeDataString(trimmed)}";
        using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseSearchResults(html);
    }

    public async Task<AnimeDetails> GetDetailsAsync(string animeId, CancellationToken cancellationToken = default)
    {
        var (kind, slug) = ParseTargetId(animeId);
        if (string.IsNullOrEmpty(slug))
        {
            return new AnimeDetails();
        }

        var pageUrl = $"{BaseUrl}/{kind}/{Uri.EscapeDataString(slug)}";
        using var response = await _httpClient.GetAsync(pageUrl, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var html   = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var jsonLd = ExtractPrimaryJsonLd(html);

        var title = !string.IsNullOrWhiteSpace(jsonLd?.Name)
                        ? WebUtility.HtmlDecode(jsonLd.Name.Trim())
                        : ExtractHeadingTitle(html);

        var summary = !string.IsNullOrWhiteSpace(jsonLd?.Description)
                          ? WebUtility.HtmlDecode(jsonLd.Description.Trim())
                          : string.Empty;

        var posterUrl = ToAbsoluteUrl(jsonLd?.Image);
        var isMovie = kind.Equals("film", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(jsonLd?.Type, "Movie", StringComparison.OrdinalIgnoreCase);

        var details = new AnimeDetails
        {
            Title     = title,
            PosterUrl = posterUrl,
            Summary   = summary,
            Format    = isMovie ? ContentFormat.Movie : ContentFormat.Tv
        };

        var aniListId = ExtractAniListId(jsonLd?.SameAs);
        if (!string.IsNullOrEmpty(aniListId))
        {
            details.SeasonMappings.Add(new SeasonMapping
            {
                SeasonNumber = 1,
                AniListId    = aniListId
            });
        }

        if (isMovie)
        {
            var filmSources = ExtractSourcesFromHtml(html);
            if (filmSources.Count > 0)
            {
                details.Episodes.Add(new Episode
                {
                    Id     = $"film/{slug}",
                    Title  = "Film",
                    Number = 1,
                    Season = 1
                });
            }
        }
        else
        {
            details.Episodes = ParseEpisodes(html, slug);
        }

        return details;
    }

    public async Task<List<string>> GetGroupsAsync(string episodeId, CancellationToken cancellationToken = default)
    {
        var sources = await FetchEpisodeSourcesAsync(episodeId, cancellationToken).ConfigureAwait(false);
        return sources.Select(ResolveGroupName)
                      .Distinct(StringComparer.OrdinalIgnoreCase)
                      .ToList();
    }

    public async Task<List<VideoSource>> GetVideoSourcesAsync(string episodeId,
        string?                                                      group             = null,
        CancellationToken                                            cancellationToken = default)
    {
        var rawSources = await FetchEpisodeSourcesAsync(episodeId, cancellationToken).ConfigureAwait(false);
        var filtered = string.IsNullOrWhiteSpace(group)
                           ? rawSources
                           : rawSources.Where(s => ResolveGroupName(s).Equals(group, StringComparison.OrdinalIgnoreCase))
                                       .ToList();

        var tasks = filtered.Select(s => BuildVideoSourceAsync(s, cancellationToken));
        return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
    }

    private List<SearchResult> ParseSearchResults(string html)
    {
        var results = new List<SearchResult>();
        var seen    = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in SearchCardRegex().Matches(html))
        {
            var kind = match.Groups["kind"].Value.ToLowerInvariant();
            var slug = match.Groups["slug"].Value.Trim();
            var body = match.Groups["body"].Value;

            var titleMatch = CardTitleRegex().Match(body);
            if (!titleMatch.Success)
            {
                continue;
            }

            var id = $"{kind}~{slug}";
            if (!seen.Add(id))
            {
                continue;
            }

            var title = WebUtility.HtmlDecode(titleMatch.Groups["title"].Value.Trim());
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var subtitleGroup = titleMatch.Groups["subtitle"];
            var altTitle = subtitleGroup.Success
                               ? WebUtility.HtmlDecode(subtitleGroup.Value.Trim())
                               : null;

            List<string> altTitles = !string.IsNullOrWhiteSpace(altTitle)
                                     && !altTitle.Equals(title, StringComparison.OrdinalIgnoreCase)
                                         ? [altTitle]
                                         : [];

            results.Add(new SearchResult
            {
                Id                = id,
                Title             = title,
                ProviderName      = Name,
                Type              = ProviderType.Anime,
                Format            = kind == "film" ? ContentFormat.Movie : ContentFormat.Tv,
                AlternativeTitles = altTitles,
                PosterUrl         = ExtractCardImageUrl(body),
                Url               = $"{BaseUrl}/{kind}/{slug}"
            });
        }

        return results;
    }

    private string? ExtractCardImageUrl(string cardBodyHtml)
    {
        var srcMatch = ImgSrcRegex().Match(cardBodyHtml);
        if (srcMatch.Success)
        {
            return ToAbsoluteUrl(WebUtility.HtmlDecode(srcMatch.Groups[1].Value));
        }

        var origMatch = ImgOriginalSrcRegex().Match(cardBodyHtml);
        return origMatch.Success
                   ? ToAbsoluteUrl(WebUtility.HtmlDecode(origMatch.Groups[1].Value))
                   : null;
    }

    private static List<Episode> ParseEpisodes(string html, string expectedSlug)
    {
        var episodes = new List<Episode>();
        var seen     = new HashSet<(int Season, double Number)>();

        foreach (Match match in EpisodeCardRegex().Matches(html))
        {
            var body = match.Groups["body"].Value;
            if (!body.Contains("episode-number", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var cardSlug = match.Groups["slug"].Value.Trim();
            if (!cardSlug.Equals(expectedSlug, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!int.TryParse(match.Groups["season"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                              out var season))
            {
                continue;
            }

            var epRaw = match.Groups["ep"].Value.Replace('-', '.');
            if (!double.TryParse(epRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var epNum))
            {
                continue;
            }

            if (!seen.Add((season, epNum)))
            {
                continue;
            }

            var customMatch = EpisodeCustomTitleRegex().Match(body);
            var title       = CleanEpisodeTitle(customMatch.Success ? customMatch.Groups[1].Value : null, epNum);

            episodes.Add(new Episode
            {
                Id     = $"anime/{cardSlug}/sezon-{season}/bolum-{match.Groups["ep"].Value}",
                Title  = title,
                Number = epNum,
                Season = season
            });
        }

        return episodes.OrderBy(e => e.Season ?? 1)
                       .ThenBy(e => e.Number)
                       .ToList();
    }

    private static string CleanEpisodeTitle(string? rawTitle, double epNum)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return $"{FormatEpisodeNumber(epNum)}. Bölüm";
        }

        var decoded = WebUtility.HtmlDecode(rawTitle).Trim();
        var dashIdx = decoded.IndexOf(" — ", StringComparison.Ordinal);
        if (dashIdx >= 0 && dashIdx + 3 < decoded.Length)
        {
            var suffix = decoded[(dashIdx + 3)..].Trim();
            if (!string.IsNullOrEmpty(suffix))
            {
                return suffix;
            }
        }

        return string.IsNullOrEmpty(decoded) ? $"{FormatEpisodeNumber(epNum)}. Bölüm" : decoded;
    }

    private static string FormatEpisodeNumber(double number)
    {
        return number.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private async Task<List<AnizumeSourceDto>> FetchEpisodeSourcesAsync(string episodeId,
        CancellationToken                                                      cancellationToken)
    {
        var path = ParseEpisodePath(episodeId);
        if (string.IsNullOrEmpty(path))
        {
            return [];
        }

        var url = $"{BaseUrl}/{path}";
        using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ExtractSourcesFromHtml(html);
    }

    private List<AnizumeSourceDto> ExtractSourcesFromHtml(string html)
    {
        var match = AnimeSourcesScriptRegex().Match(html);
        if (!match.Success)
        {
            return [];
        }

        var json = match.Groups["json"].Value.Trim();
        if (string.IsNullOrEmpty(json) || json == "null")
        {
            return [];
        }

        try
        {
            var sources = JsonSerializer.Deserialize<List<AnizumeSourceDto>>(json, JsonOptions);
            if (sources is null)
            {
                return [];
            }

            return sources.Where(s => !string.IsNullOrWhiteSpace(s.SourceUrl))
                          .OrderBy(s => s.Order)
                          .ToList();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "failed to deserialize anime-sources JSON");
            return [];
        }
    }

    private async Task<VideoSource> BuildVideoSourceAsync(AnizumeSourceDto dto, CancellationToken cancellationToken)
    {
        var sourceUrl = dto.SourceUrl!.Trim();
        var groupName = ResolveGroupName(dto);
        var videoType = DetermineVideoType(dto);

        if (dto is { SourceType: 3, UseAuthenticatedMediaRequests: true })
        {
            _logger.LogDebug("Anizume source {Id} requires authenticated media signing", dto.Id);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = $"{BaseUrl}/",
            ["Origin"]  = BaseUrl
        };

        List<Subtitle>? subtitles = null;
        if (videoType == VideoType.M3U8)
        {
            subtitles = await TryExtractM3u8SubtitlesAsync(sourceUrl, cancellationToken).ConfigureAwait(false);
        }

        var hasTurkish = subtitles?.Any(s => s.Language.StartsWith("tr", StringComparison.OrdinalIgnoreCase)) ?? false;

        return new VideoSource
        {
            Url       = sourceUrl,
            Group     = groupName,
            Type      = videoType,
            Hoster    = "Anizume",
            Language  = hasTurkish ? "tr" : null,
            Headers   = headers,
            Subtitles = subtitles is { Count: > 0 } ? subtitles : null
        };
    }

    private async Task<List<Subtitle>?> TryExtractM3u8SubtitlesAsync(string masterUrl,
        CancellationToken                                                   cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(masterUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var manifest = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(manifest) || !Uri.TryCreate(masterUrl, UriKind.Absolute, out var masterUri))
            {
                return null;
            }

            var candidates = ParseSubtitleMediaEntries(manifest, masterUri);
            if (candidates.Count == 0)
            {
                return null;
            }

            var selected = SelectPreferredSubtitleEntries(candidates);
            var resolved = await Task.WhenAll(selected.Select(entry => ResolveSubtitleVttAsync(entry, cancellationToken)))
                                     .ConfigureAwait(false);

            var list = resolved.Where(static s => s is not null).Cast<Subtitle>().ToList();
            return list.Count > 0 ? list : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "failed to extract M3U8 subtitles from {Url}", masterUrl);
            return null;
        }
    }

    private static List<HlsSubtitleCandidate> ParseSubtitleMediaEntries(string manifest, Uri masterUri)
    {
        var list = new List<HlsSubtitleCandidate>();

        foreach (var rawLine in manifest.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase)
                || !line.Contains("TYPE=SUBTITLES", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var uriMatch = HlsUriRegex().Match(line);
            if (!uriMatch.Success || !Uri.TryCreate(masterUri, uriMatch.Groups[1].Value, out var subUri))
            {
                continue;
            }

            var langMatch = HlsLanguageRegex().Match(line);
            var nameMatch = HlsNameRegex().Match(line);
            var lang      = langMatch.Success ? langMatch.Groups[1].Value.Trim() : "und";
            var label     = nameMatch.Success ? nameMatch.Groups[1].Value.Trim() : lang;

            list.Add(new HlsSubtitleCandidate(lang, label, subUri.AbsoluteUri));
        }

        return list;
    }

    private static List<HlsSubtitleCandidate> SelectPreferredSubtitleEntries(List<HlsSubtitleCandidate> candidates)
    {
        var selected = new List<HlsSubtitleCandidate>();

        foreach (var tr in candidates.Where(c => c.Language.StartsWith("tr", StringComparison.OrdinalIgnoreCase)
                                                 || c.Label.Contains("Türkçe", StringComparison.OrdinalIgnoreCase)))
        {
            selected.Add(tr);
        }

        var en = candidates.FirstOrDefault(c => c.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase));
        if (en is not null)
        {
            selected.Add(en);
        }

        if (selected.Count == 0 && candidates.Count > 0)
        {
            selected.Add(candidates[0]);
        }

        return selected.DistinctBy(c => c.PlaylistUrl).ToList();
    }

    private async Task<Subtitle?> ResolveSubtitleVttAsync(HlsSubtitleCandidate candidate,
        CancellationToken                                                      cancellationToken)
    {
        using var response = await _httpClient.GetAsync(candidate.PlaylistUrl, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var playlist = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(playlist)
            || !Uri.TryCreate(candidate.PlaylistUrl, UriKind.Absolute, out var playlistUri))
        {
            return null;
        }

        var vttLine = playlist.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                              .Select(l => l.Trim())
                              .FirstOrDefault(l => !l.StartsWith('#') && !string.IsNullOrWhiteSpace(l));

        if (string.IsNullOrEmpty(vttLine) || !Uri.TryCreate(playlistUri, vttLine, out var vttUri))
        {
            return null;
        }

        return new Subtitle
        {
            Url      = vttUri.AbsoluteUri,
            Language = candidate.Language,
            Label    = candidate.Label,
            Format   = vttUri.AbsolutePath.EndsWith(".srt", StringComparison.OrdinalIgnoreCase) ? "srt" : "vtt"
        };
    }

    private static string ResolveGroupName(AnizumeSourceDto source)
    {
        if (!string.IsNullOrWhiteSpace(source.Name))
        {
            return source.Name.Trim();
        }

        return !string.IsNullOrWhiteSpace(source.Title) ? source.Title.Trim() : "Alfa";
    }

    private static VideoType DetermineVideoType(AnizumeSourceDto source)
    {
        if (source.SourceType == 1)
        {
            return VideoType.Embed;
        }

        var url = source.SourceUrl ?? string.Empty;
        if (url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return VideoType.M3U8;
        }

        return url.Contains(".mp4", StringComparison.OrdinalIgnoreCase)
                   ? VideoType.Mp4
                   : VideoType.Unknown;
    }

    private static (string Kind, string Slug) ParseTargetId(string animeId)
    {
        var input = animeId.Trim();
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri))
        {
            input = uri.AbsolutePath;
        }

        input = input.Trim('/');

        if (input.StartsWith("anime~", StringComparison.OrdinalIgnoreCase))
        {
            return ("anime", input["anime~".Length..]);
        }

        if (input.StartsWith("film~", StringComparison.OrdinalIgnoreCase))
        {
            return ("film", input["film~".Length..]);
        }

        if (input.StartsWith("anime/", StringComparison.OrdinalIgnoreCase))
        {
            var rest = input["anime/".Length..];
            var slash = rest.IndexOf('/');
            return ("anime", slash >= 0 ? rest[..slash] : rest);
        }

        if (input.StartsWith("film/", StringComparison.OrdinalIgnoreCase))
        {
            var rest = input["film/".Length..];
            var slash = rest.IndexOf('/');
            return ("film", slash >= 0 ? rest[..slash] : rest);
        }

        return ("anime", input);
    }

    private static string ParseEpisodePath(string episodeId)
    {
        var input = episodeId.Trim();
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri))
        {
            input = uri.AbsolutePath;
        }

        return input.Trim('/');
    }

    private AnizumeJsonLd? ExtractPrimaryJsonLd(string html)
    {
        foreach (Match match in JsonLdRegex().Matches(html))
        {
            var rawJson = match.Groups["json"].Value.Trim();
            if (string.IsNullOrEmpty(rawJson))
            {
                continue;
            }

            try
            {
                var doc = JsonSerializer.Deserialize<AnizumeJsonLd>(rawJson, JsonOptions);
                if (doc is { Type: "TVSeries" or "Movie" })
                {
                    return doc;
                }
            }
            catch (JsonException)
            {
                // ignored
            }
        }

        return null;
    }

    private static string ExtractHeadingTitle(string html)
    {
        var match = H1Regex().Match(html);
        return match.Success
                   ? WebUtility.HtmlDecode(HtmlTagRegex().Replace(match.Groups[1].Value, string.Empty).Trim())
                   : string.Empty;
    }

    private static string? ExtractAniListId(string? sameAs)
    {
        if (string.IsNullOrWhiteSpace(sameAs))
        {
            return null;
        }

        var match = AniListIdRegex().Match(sameAs);
        return match.Success ? match.Groups[1].Value : null;
    }

    private string? ToAbsoluteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return trimmed.StartsWith('/') ? $"{BaseUrl}{trimmed}" : $"{BaseUrl}/{trimmed}";
    }

    [GeneratedRegex(@"<a\b[^>]*\bhref\s*=\s*[""']/(?<kind>anime|film)/(?<slug>[^/""'?#]+)[""'][^>]*>(?<body>.*?)</a>",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SearchCardRegex();

    [GeneratedRegex(@"<span>\s*<strong>(?<title>.*?)</strong>(?:\s*<small>(?<subtitle>.*?)</small>)?",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CardTitleRegex();

    [GeneratedRegex(@"<img\b[^>]*\bsrc\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ImgSrcRegex();

    [GeneratedRegex(@"\bdata-original-src\s*=\s*[""']([^""']+)[""']",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ImgOriginalSrcRegex();

    [GeneratedRegex(@"<a\b[^>]*\bhref\s*=\s*[""']/anime/(?<slug>[^/""']+)/sezon-(?<season>\d+)/bolum-(?<ep>\d+(?:[.-]\d+)?)[""'][^>]*>(?<body>.*?)</a>",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex EpisodeCardRegex();

    [GeneratedRegex(@"<small\b[^>]*\bclass\s*=\s*[""'][^""']*episode-custom-title[^""']*[""'][^>]*>(.*?)</small>",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex EpisodeCustomTitleRegex();

    [GeneratedRegex(@"<script\b[^>]*\btype\s*=\s*[""']application/ld\+json[""'][^>]*>(?<json>.*?)</script>",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex JsonLdRegex();

    [GeneratedRegex(@"<script\b[^>]*\bid\s*=\s*[""']anime-sources[""'][^>]*>(?<json>.*?)</script>",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnimeSourcesScriptRegex();

    [GeneratedRegex(@"<h1\b[^>]*>(.*?)</h1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex H1Regex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"anilist\.co/anime/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex AniListIdRegex();

    [GeneratedRegex(@"URI=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex HlsUriRegex();

    [GeneratedRegex(@"LANGUAGE=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex HlsLanguageRegex();

    [GeneratedRegex(@"NAME=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex HlsNameRegex();

    private sealed record HlsSubtitleCandidate(string Language, string Label, string PlaylistUrl);

    private sealed class AnizumeJsonLd
    {
        [JsonPropertyName("@type")]
        public string? Type { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("image")]
        public string? Image { get; set; }

        [JsonPropertyName("sameAs")]
        public string? SameAs { get; set; }
    }

    private sealed class AnizumeSourceDto
    {
        public int     ID                            { get; set; }
        public int     SourceType                    { get; set; }
        public string? SourceUrl                     { get; set; }
        public string? Name                          { get; set; }
        public int     Order                         { get; set; }
        public string? Title                         { get; set; }
        public bool    UseAuthenticatedMediaRequests { get; set; }

        [JsonIgnore]
        public int Id => ID;
    }
}
