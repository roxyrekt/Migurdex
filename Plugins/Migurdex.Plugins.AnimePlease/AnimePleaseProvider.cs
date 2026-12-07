using Microsoft.Extensions.Logging;
using Migurdex.Shared.Enums;
using Migurdex.Shared.Interfaces;
using Migurdex.Shared.Models;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Migurdex.Plugins.AnimePlease;

public partial class AnimePleaseProvider : IAnimeProvider
{
    private const string ApiBase = "https://api.animeplease.com";
    private const string SiteBase = "https://animeplease.com";
    private const string DefaultGroup = "AnimePlease";

    private readonly HttpClient _httpClient;
    private readonly ILogger<AnimePleaseProvider> _logger;

    public AnimePleaseProvider(ISharedBridge bridge, ILogger<AnimePleaseProvider> logger)
    {
        _httpClient = bridge.CreateHttpClient(o => o.AllowAutoRedirect = true);
        _logger = logger;

        _httpClient.DefaultRequestHeaders.Add("Accept", "application/json");
        _httpClient.DefaultRequestHeaders.Add("Origin", SiteBase);
        _httpClient.DefaultRequestHeaders.Add("Referer", $"{SiteBase}/");
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/147.0.0.0 Safari/537.36");
    }

    public string Name => "AnimePlease";
    public string BaseUrl => SiteBase;
    public ProviderType Type => ProviderType.Anime;

    public async Task<List<SearchResult>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return [];
            }

            var url = $"{ApiBase}/titles?q={Uri.EscapeDataString(query.Trim())}&limit=24";
            var response = await _httpClient.GetFromJsonAsync<ApiEnvelope<SearchData>>(url, cancellationToken);
            var items = response?.Data?.Items;

            if (items is null || items.Count == 0)
            {
                return [];
            }

            var results = new List<SearchResult>(items.Count);
            foreach (var item in items)
            {
                if (!item.Watchable || string.IsNullOrWhiteSpace(item.Uuid) || string.IsNullOrWhiteSpace(item.Slug))
                {
                    continue;
                }

                var title = FirstNonEmpty(item.Name, item.TitleTurkish, item.TitleRomaji, item.Slug) ?? item.Slug;
                var format = ParseFormat(item.Type);
                if (format is ContentFormat.Tv or ContentFormat.Unknown
                    && (AnimeDetails.IsMovieTitle(title) || AnimeDetails.IsMovieTitle(item.TitleRomaji)))
                {
                    format = ContentFormat.Movie;
                }

                var altTitles = new List<string>();
                if (!string.IsNullOrWhiteSpace(item.TitleTurkish)
                    && !item.TitleTurkish.Equals(title, StringComparison.OrdinalIgnoreCase))
                {
                    altTitles.Add(item.TitleTurkish.Trim());
                }

                results.Add(new SearchResult
                {
                    Id = $"{item.Uuid}~{item.Slug}",
                    Title = title,
                    EnglishTitle = NullIfBlank(item.Name),
                    RomajiTitle = NullIfBlank(item.TitleRomaji),
                    AlternativeTitles = altTitles,
                    PosterUrl = NullIfBlank(item.PosterPath),
                    Year = item.Year?.ToString(CultureInfo.InvariantCulture),
                    Score = item.VoteAverage,
                    Categories = item.Genres,
                    Url = $"{SiteBase}/anime/{item.Slug}",
                    ProviderName = Name,
                    Type = ProviderType.Anime,
                    Format = format
                });
            }

            return results;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "search failed for query: {Query}", query);

            throw;
        }
    }

    public async Task<AnimeDetails> GetDetailsAsync(string animeId, CancellationToken cancellationToken = default)
    {
        try
        {
            var (uuid, slug) = ParseAnimeId(animeId);
            if (string.IsNullOrWhiteSpace(uuid) && string.IsNullOrWhiteSpace(slug))
            {
                throw new InvalidOperationException($"Anime bulunamadı: {animeId}");
            }

            PageMetadata? pageMetadata = null;
            List<SeasonData> seasons;

            if (!string.IsNullOrWhiteSpace(uuid) && !string.IsNullOrWhiteSpace(slug))
            {
                var pageTask = TryFetchPageMetadataAsync(slug, cancellationToken);
                var episodesTask = FetchEpisodesAsync(uuid, cancellationToken);
                await Task.WhenAll(pageTask, episodesTask);

                pageMetadata = await pageTask;
                seasons = await episodesTask;
            }
            else if (!string.IsNullOrWhiteSpace(uuid))
            {
                seasons = await FetchEpisodesAsync(uuid, cancellationToken);
            }
            else
            {
                pageMetadata = await TryFetchPageMetadataAsync(slug!, cancellationToken);
                uuid = pageMetadata?.Uuid ?? await TryResolveUuidBySearchAsync(slug!, cancellationToken);

                if (string.IsNullOrWhiteSpace(uuid))
                {
                    throw new InvalidOperationException($"Anime bulunamadı: {animeId}");
                }

                seasons = await FetchEpisodesAsync(uuid, cancellationToken);
            }

            return BuildAnimeDetails(slug ?? uuid!, uuid!, pageMetadata, seasons);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "failed to get details for {AnimeId}", animeId);

            throw;
        }
    }

    public async Task<List<string>> GetGroupsAsync(string episodeId, CancellationToken cancellationToken = default)
    {
        try
        {
            var playback = await FetchPlaybackAsync(episodeId, cancellationToken);
            if (playback?.Fansubs is not { Count: > 0 })
            {
                return [];
            }

            var groups = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var fansub in playback.Fansubs)
            {
                var groupName = ResolveGroupName(fansub.FansubName);
                if (seen.Add(groupName))
                {
                    groups.Add(groupName);
                }
            }

            return groups;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "failed to get groups for episode {EpisodeId}", episodeId);

            throw;
        }
    }

    public async Task<List<VideoSource>> GetVideoSourcesAsync(string episodeId,
        string? group = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var playback = await FetchPlaybackAsync(episodeId, cancellationToken);
            if (playback?.Fansubs is not { Count: > 0 })
            {
                return [];
            }

            var targetGroup = string.IsNullOrWhiteSpace(group) ? null : group.Trim();
            var sources = new List<VideoSource>();

            foreach (var fansub in playback.Fansubs)
            {
                var groupName = ResolveGroupName(fansub.FansubName);
                if (targetGroup is not null
                    && !groupName.Equals(targetGroup, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (fansub.Sources is not { Count: > 0 })
                {
                    continue;
                }

                var subtitles = BuildSubtitles(fansub.Subtitles);

                foreach (var src in fansub.Sources)
                {
                    if (string.IsNullOrWhiteSpace(src.Url))
                    {
                        continue;
                    }

                    sources.Add(new VideoSource
                    {
                        Url = src.Url,
                        Quality = string.IsNullOrWhiteSpace(src.Quality) ? "Auto" : src.Quality.Trim(),
                        Width = src.Width,
                        Height = src.Height,
                        Bitrate = src.Bitrate,
                        DurationSeconds = src.DurationSec,
                        Type = ParseVideoType(src.Mime, src.Url),
                        Hoster = DefaultGroup,
                        Group = groupName,
                        Subtitles = subtitles
                    });
                }
            }

            return sources;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "failed to get video sources for episode {EpisodeId}", episodeId);

            throw;
        }
    }

    private async Task<List<SeasonData>> FetchEpisodesAsync(string uuid, CancellationToken cancellationToken)
    {
        var url = $"{ApiBase}/titles/{Uri.EscapeDataString(uuid)}/episodes";
        var response = await _httpClient.GetFromJsonAsync<ApiEnvelope<EpisodesData>>(url, cancellationToken);

        return response?.Data?.Seasons ?? [];
    }

    private async Task<PlaybackData?> FetchPlaybackAsync(string episodeId, CancellationToken cancellationToken)
    {
        if (!TryParseEpisodeId(episodeId, out var parsed))
        {
            return null;
        }

        var url = $"{ApiBase}/playback/{Uri.EscapeDataString(parsed.AnimeUuid)}"
                  + $"?season={parsed.Season.ToString(CultureInfo.InvariantCulture)}"
                  + $"&episode={parsed.Episode.ToString(CultureInfo.InvariantCulture)}"
                  + $"&episode_type={Uri.EscapeDataString(parsed.EpisodeType)}";

        using var response = await _httpClient.GetAsync(url, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        var envelope = await response.Content.ReadFromJsonAsync<ApiEnvelope<PlaybackData>>(cancellationToken);

        return envelope?.Data;
    }

    private async Task<PageMetadata?> TryFetchPageMetadataAsync(string slug, CancellationToken cancellationToken)
    {
        try
        {
            var url = $"{SiteBase}/anime/{Uri.EscapeDataString(slug)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var html = await response.Content.ReadAsStringAsync(cancellationToken);

            return string.IsNullOrEmpty(html) ? null : ParsePageMetadata(html);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "failed to fetch anime page metadata for slug {Slug}", slug);

            return null;
        }
    }

    private async Task<string?> TryResolveUuidBySearchAsync(string slug, CancellationToken cancellationToken)
    {
        var queryText = slug.Replace('-', ' ').Trim();
        if (string.IsNullOrWhiteSpace(queryText))
        {
            return null;
        }

        var url = $"{ApiBase}/titles/search?q={Uri.EscapeDataString(queryText)}&limit=10";
        var response = await _httpClient.GetFromJsonAsync<ApiEnvelope<SearchData>>(url, cancellationToken);
        var match = response?.Data?.Items?.FirstOrDefault(
                        x => string.Equals(x.Slug, slug, StringComparison.OrdinalIgnoreCase));

        return NullIfBlank(match?.Uuid);
    }

    private static AnimeDetails BuildAnimeDetails(string displayFallback,
        string uuid,
        PageMetadata? pageMetadata,
        List<SeasonData> seasons)
    {
        var title = FirstNonEmpty(pageMetadata?.Title, displayFallback) ?? displayFallback;
        var summary = pageMetadata?.Summary ?? string.Empty;
        var format = pageMetadata?.Format ?? ContentFormat.Tv;

        if (format is ContentFormat.Tv or ContentFormat.Unknown
            && (seasons is [{ Season: <= 0, Episodes: [{ EpisodeType: "movie" }] }]
                || AnimeDetails.IsMovieTitle(title)))
        {
            format = ContentFormat.Movie;
        }

        var details = new AnimeDetails
        {
            Title = title,
            PosterUrl = pageMetadata?.PosterUrl,
            Summary = summary,
            Format = format
        };

        var seasonNumbers = new SortedSet<int>();

        foreach (var season in seasons.OrderBy(s => s.Season))
        {
            if (season.Episodes is null)
            {
                continue;
            }

            foreach (var ep in season.Episodes.OrderBy(e => e.Episode))
            {
                var rawSeason = ep.Season ?? season.Season;
                var displaySeason = rawSeason <= 0 ? 1 : rawSeason;
                var epType = string.IsNullOrWhiteSpace(ep.EpisodeType) ? "regular" : ep.EpisodeType.Trim();
                var episodeNumStr = ep.Episode.ToString(CultureInfo.InvariantCulture);

                seasonNumbers.Add(displaySeason);
                details.Episodes.Add(new Episode
                {
                    Id = $"{uuid}/{rawSeason.ToString(CultureInfo.InvariantCulture)}/{episodeNumStr}/{epType}",
                    Title = FormatEpisodeTitle(ep, format),
                    Number = ep.Episode,
                    Season = displaySeason
                });
            }
        }

        foreach (var sNum in seasonNumbers)
        {
            details.SeasonMappings.Add(new SeasonMapping
            {
                SeasonNumber = sNum
            });
        }

        return details;
    }

    private static PageMetadata ParsePageMetadata(string html)
    {
        string? uuid = null;
        string? title = null;
        string? summary = null;
        string? posterUrl = null;
        ContentFormat? format = null;

        var titleImageMatch = TitleImageUuidRegex().Match(html);
        if (titleImageMatch.Success)
        {
            uuid = titleImageMatch.Groups[1].Value;
        }
        else
        {
            var jsonUuidMatch = JsonUuidRegex().Match(html);
            if (jsonUuidMatch.Success)
            {
                uuid = jsonUuidMatch.Groups[1].Value;
            }
        }

        foreach (Match match in JsonLdRegex().Matches(html))
        {
            var json = match.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(json))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var node = root.TryGetProperty("@graph", out var graph)
                                 && graph.ValueKind == JsonValueKind.Array
                                 && graph.GetArrayLength() > 0
                                     ? graph[0]
                                     : root;

                if (node.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (node.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                {
                    title ??= NullIfBlank(nameProp.GetString());
                }

                if (node.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String)
                {
                    summary ??= NullIfBlank(descProp.GetString());
                }

                if (node.TryGetProperty("image", out var imgProp) && imgProp.ValueKind == JsonValueKind.String)
                {
                    posterUrl ??= NullIfBlank(imgProp.GetString());
                }

                if (node.TryGetProperty("@type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
                {
                    format ??= typeProp.GetString()?.Equals("Movie", StringComparison.OrdinalIgnoreCase) == true
                                   ? ContentFormat.Movie
                                   : ContentFormat.Tv;
                }
            }
            catch (JsonException)
            {
                // ignored
            }
        }

        return new PageMetadata(uuid, title, summary, posterUrl, format);
    }

    private static (string? Uuid, string? Slug) ParseAnimeId(string animeId)
    {
        var value = (animeId ?? string.Empty).Trim().Trim('/');
        if (value.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            value = uri.AbsolutePath.Trim('/');
        }

        if (value.StartsWith("anime/", StringComparison.OrdinalIgnoreCase))
        {
            value = value["anime/".Length..];
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return (null, null);
        }

        var separatorIndex = value.IndexOf('~');
        if (separatorIndex > 0)
        {
            var uuidPart = value[..separatorIndex].Trim();
            var slugPart = value[(separatorIndex + 1)..].Trim();
            if (Guid.TryParse(uuidPart, out _))
            {
                return (uuidPart, NullIfBlank(slugPart));
            }
        }

        return Guid.TryParse(value, out _) ? (value, null) : (null, value);
    }

    private static List<Subtitle>? BuildSubtitles(List<PlaybackSubtitleItem>? subtitles)
    {
        if (subtitles is not { Count: > 0 })
        {
            return null;
        }

        var list = new List<Subtitle>(subtitles.Count);
        foreach (var sub in subtitles)
        {
            if (string.IsNullOrWhiteSpace(sub.Url))
            {
                continue;
            }

            list.Add(new Subtitle
            {
                Url = sub.Url,
                Language = "tr",
                Label = "Türkçe",
                Format = "vtt"
            });
        }

        return list.Count > 0 ? list : null;
    }

    private static string ResolveGroupName(string? fansubName)
    {
        return string.IsNullOrWhiteSpace(fansubName) ? DefaultGroup : fansubName.Trim();
    }

    private static string FormatEpisodeTitle(EpisodeItem ep, ContentFormat format)
    {
        if (!string.IsNullOrWhiteSpace(ep.Title))
        {
            return ep.Title.Trim();
        }

        return format == ContentFormat.Movie
                   ? "Film"
                   : $"{ep.Episode.ToString(CultureInfo.InvariantCulture)}. Bölüm";
    }

    private static ContentFormat ParseFormat(string? type)
    {
        return (type ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "movie" or "film" => ContentFormat.Movie,
            "ova" => ContentFormat.Ova,
            "special" => ContentFormat.Special,
            _ => ContentFormat.Tv
        };
    }

    private static VideoType ParseVideoType(string? mime, string url)
    {
        if (!string.IsNullOrWhiteSpace(mime))
        {
            if (mime.Contains("mpegurl", StringComparison.OrdinalIgnoreCase))
            {
                return VideoType.M3U8;
            }

            if (mime.Contains("mp4", StringComparison.OrdinalIgnoreCase))
            {
                return VideoType.Mp4;
            }
        }

        return url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
                   ? VideoType.M3U8
                   : VideoType.Unknown;
    }

    private static bool TryParseEpisodeId(string episodeId, out ParsedEpisodeId parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(episodeId))
        {
            return false;
        }

        var parts = episodeId.Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4)
        {
            return false;
        }

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var season)
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var episode))
        {
            return false;
        }

        var uuid = parts[0];
        var episodeType = parts[3];
        if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(episodeType))
        {
            return false;
        }

        parsed = new ParsedEpisodeId(uuid, season, episode, episodeType);

        return true;
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static string? NullIfBlank(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    [GeneratedRegex(@"title-images/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/", RegexOptions.IgnoreCase)]
    private static partial Regex TitleImageUuidRegex();

    [GeneratedRegex(@"""uuid""\s*:\s*""([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})""", RegexOptions.IgnoreCase)]
    private static partial Regex JsonUuidRegex();

    [GeneratedRegex(@"<script[^>]*type\s*=\s*[""']application/ld\+json[""'][^>]*>([\s\S]*?)</script>", RegexOptions.IgnoreCase)]
    private static partial Regex JsonLdRegex();

    private readonly record struct ParsedEpisodeId(string AnimeUuid, int Season, double Episode, string EpisodeType);

    private sealed record PageMetadata(
        string? Uuid,
        string? Title,
        string? Summary,
        string? PosterUrl,
        ContentFormat? Format);

    private sealed class ApiEnvelope<T>
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("data")]
        public T? Data { get; set; }
    }

    private sealed class SearchData
    {
        [JsonPropertyName("items")]
        public List<SearchItem>? Items { get; set; }
    }

    private sealed class SearchItem
    {
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }

        [JsonPropertyName("slug")]
        public string? Slug { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("titleTurkish")]
        public string? TitleTurkish { get; set; }

        [JsonPropertyName("titleRomaji")]
        public string? TitleRomaji { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("posterPath")]
        public string? PosterPath { get; set; }

        [JsonPropertyName("year")]
        public int? Year { get; set; }

        [JsonPropertyName("voteAverage")]
        public double? VoteAverage { get; set; }

        [JsonPropertyName("genres")]
        public List<string>? Genres { get; set; }

        [JsonPropertyName("watchable")]
        public bool Watchable { get; set; }
    }

    private sealed class EpisodesData
    {
        [JsonPropertyName("seasons")]
        public List<SeasonData>? Seasons { get; set; }
    }

    private sealed class SeasonData
    {
        [JsonPropertyName("season")]
        public int Season { get; set; }

        [JsonPropertyName("episodes")]
        public List<EpisodeItem>? Episodes { get; set; }
    }

    private sealed class EpisodeItem
    {
        [JsonPropertyName("season")]
        public int? Season { get; set; }

        [JsonPropertyName("episode")]
        public double Episode { get; set; }

        [JsonPropertyName("episodeType")]
        public string? EpisodeType { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }
    }

    private sealed class PlaybackData
    {
        [JsonPropertyName("fansubs")]
        public List<PlaybackFansubItem>? Fansubs { get; set; }
    }

    private sealed class PlaybackFansubItem
    {
        [JsonPropertyName("fansubName")]
        public string? FansubName { get; set; }

        [JsonPropertyName("sources")]
        public List<PlaybackSourceItem>? Sources { get; set; }

        [JsonPropertyName("subtitles")]
        public List<PlaybackSubtitleItem>? Subtitles { get; set; }
    }

    private sealed class PlaybackSourceItem
    {
        [JsonPropertyName("mime")]
        public string? Mime { get; set; }

        [JsonPropertyName("quality")]
        public string? Quality { get; set; }

        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("width")]
        public int? Width { get; set; }

        [JsonPropertyName("height")]
        public int? Height { get; set; }

        [JsonPropertyName("bitrate")]
        public long? Bitrate { get; set; }

        [JsonPropertyName("durationSec")]
        public double? DurationSec { get; set; }
    }

    private sealed class PlaybackSubtitleItem
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }
    }
}
