using Microsoft.Extensions.Logging;
using Migurdex.Shared.Enums;
using Migurdex.Shared.Interfaces;
using Migurdex.Shared.Models;
using Migurdex.Shared.Update;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Migurdex.Plugins.Animim;

public class AnimimProvider : IAnimeProvider
{
    private const string ApiUrl = "https://api.animim.app/api/v1/migurdex";

    private readonly HttpClient              _httpClient;
    private readonly ILogger<AnimimProvider> _logger;
    private readonly string                  _userAgent;

    public AnimimProvider(ISharedBridge bridge)
    {
        _userAgent  = BuildUserAgent();
        _httpClient = bridge.CreateHttpClient(o => o.SkipDefaultHeaders = true);
        _logger     = bridge.CreateLogger<AnimimProvider>();

        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", _userAgent);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
    }

    public string       Name    => "Animim";
    public string       BaseUrl => "https://animim.app";
    public ProviderType Type    => ProviderType.Anime;

    public async Task<List<SearchResult>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var trimmed = query?.Trim() ?? string.Empty;
        if (trimmed.Length < 2)
        {
            return [];
        }

        if (trimmed.Length > 120)
        {
            trimmed = trimmed[..120];
        }

        try
        {
            var       url      = $"{ApiUrl}/search?q={Uri.EscapeDataString(trimmed)}&limit=25";
            using var response = await SendApiGetAsync(url, cancellationToken);

            var       json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc  = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("results", out var resultsArr)
                || resultsArr.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var results = new List<SearchResult>();
            foreach (var item in resultsArr.EnumerateArray())
            {
                var id = GetStringProperty(item, "id");
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }

                var title         = GetStringProperty(item, "title") ?? string.Empty;
                var originalTitle = GetStringProperty(item, "originalTitle");
                var englishTitle  = GetStringProperty(item, "englishTitle");
                var cover         = GetStringProperty(item, "cover");
                var itemUrl       = GetStringProperty(item, "url");

                double? rating = null;
                if (item.TryGetProperty("rating", out var ratingProp) && ratingProp.ValueKind == JsonValueKind.Number)
                {
                    rating = ratingProp.GetDouble();
                }

                string? year = null;
                if (item.TryGetProperty("releaseYear", out var yearProp)
                    && yearProp.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
                {
                    year = yearProp.ValueKind == JsonValueKind.Number
                               ? yearProp.GetInt32().ToString(CultureInfo.InvariantCulture)
                               : yearProp.GetString();
                }

                var format = ParseFormat(GetStringProperty(item, "type"));

                results.Add(new SearchResult
                {
                    Id           = id,
                    Title        = title,
                    RomajiTitle  = !string.IsNullOrWhiteSpace(originalTitle) ? originalTitle : null,
                    EnglishTitle = !string.IsNullOrWhiteSpace(englishTitle) ? englishTitle : null,
                    PosterUrl    = cover,
                    Score        = rating,
                    Year         = year,
                    Format       = format,
                    Url          = !string.IsNullOrWhiteSpace(itemUrl) ? itemUrl : $"{BaseUrl}/anime/{id}",
                    ProviderName = Name,
                    Type         = ProviderType.Anime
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
            _logger.LogError(ex, "SearchAsync failed for query: {Query}", query);
            throw;
        }
    }

    public async Task<AnimeDetails> GetDetailsAsync(string animeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(animeId))
        {
            throw new ArgumentException("Anime ID boş olamaz.", nameof(animeId));
        }

        try
        {
            var       animeUrl  = $"{ApiUrl}/animes/{Uri.EscapeDataString(animeId.Trim())}";
            using var animeResp = await SendApiGetAsync(animeUrl, cancellationToken);

            var       animeJson = await animeResp.Content.ReadAsStringAsync(cancellationToken);
            using var animeDoc  = JsonDocument.Parse(animeJson);
            var       root      = animeDoc.RootElement;

            var title         = GetStringProperty(root, "title") ?? string.Empty;
            var description   = GetStringProperty(root, "description") ?? string.Empty;
            var cover         = GetStringProperty(root, "cover");
            var originalTitle = GetStringProperty(root, "originalTitle");
            var englishTitle  = GetStringProperty(root, "englishTitle");
            var format        = ParseFormat(GetStringProperty(root, "type"));

            var details = new AnimeDetails
            {
                Title        = title,
                EnglishTitle = !string.IsNullOrWhiteSpace(englishTitle) ? englishTitle : null,
                RomajiTitle  = !string.IsNullOrWhiteSpace(originalTitle) ? originalTitle : null,
                PosterUrl    = cover,
                Summary      = description,
                Format       = format
            };

            var malId     = GetIdStringProperty(root, "malId");
            var aniListId = GetIdStringProperty(root, "aniListId");

            if (!string.IsNullOrWhiteSpace(malId) || !string.IsNullOrWhiteSpace(aniListId))
            {
                details.SeasonMappings.Add(new SeasonMapping
                {
                    SeasonNumber  = 1,
                    MyAnimeListId = malId,
                    AniListId     = aniListId
                });
            }

            if (root.TryGetProperty("episodes", out var episodesArr)
                && episodesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in episodesArr.EnumerateArray())
                {
                    var epId = GetStringProperty(item, "id");
                    if (string.IsNullOrEmpty(epId))
                    {
                        continue;
                    }

                    var epTitle = GetStringProperty(item, "title") ?? string.Empty;

                    double epNum = 0;
                    if (item.TryGetProperty("number", out var numProp))
                    {
                        if (numProp.ValueKind == JsonValueKind.Number)
                        {
                            epNum = numProp.GetDouble();
                        }
                        else if (numProp.ValueKind == JsonValueKind.String
                                 && double.TryParse(numProp.GetString(),
                                                    NumberStyles.Float,
                                                    CultureInfo.InvariantCulture,
                                                    out var parsedNum))
                        {
                            epNum = parsedNum;
                        }
                    }

                    int? season = null;
                    if (item.TryGetProperty("seasonNumber", out var sProp))
                    {
                        if (sProp.ValueKind == JsonValueKind.Number)
                        {
                            season = sProp.GetInt32();
                        }
                        else if (sProp.ValueKind == JsonValueKind.String
                                 && int.TryParse(sProp.GetString(),
                                                 NumberStyles.Integer,
                                                 CultureInfo.InvariantCulture,
                                                 out var parsedSeason))
                        {
                            season = parsedSeason;
                        }
                    }

                    details.Episodes.Add(new Episode
                    {
                        Id     = epId,
                        Title  = epTitle,
                        Number = epNum,
                        Season = season
                    });
                }
            }

            return details;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetDetailsAsync failed for animeId: {AnimeId}", animeId);
            throw;
        }
    }

    public async Task<List<string>> GetGroupsAsync(string episodeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(episodeId))
        {
            return [];
        }

        try
        {
            var       url      = $"{ApiUrl}/episodes/{Uri.EscapeDataString(episodeId.Trim())}/sources";
            using var response = await SendApiGetAsync(url, cancellationToken);

            var       json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc  = JsonDocument.Parse(json);

            var groups = new List<string>();
            if (doc.RootElement.TryGetProperty("groups", out var groupsArr)
                && groupsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in groupsArr.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String)
                    {
                        var groupName = entry.GetString();
                        if (!string.IsNullOrWhiteSpace(groupName))
                        {
                            groups.Add(groupName);
                        }
                    }
                }
            }

            if (groups.Count == 0
                && doc.RootElement.TryGetProperty("sources", out var sourcesArr)
                && sourcesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sourcesArr.EnumerateArray())
                {
                    var fansubName = GetStringProperty(item, "fansubName");
                    if (!string.IsNullOrWhiteSpace(fansubName))
                    {
                        groups.Add(fansubName);
                    }
                }
            }

            return groups.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetGroupsAsync failed for episodeId: {EpisodeId}", episodeId);
            throw;
        }
    }

    public async Task<List<VideoSource>> GetVideoSourcesAsync(string episodeId,
        string?                                                      group             = null,
        CancellationToken                                            cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(episodeId))
        {
            return [];
        }

        try
        {
            var trimmedGroup = string.IsNullOrWhiteSpace(group) ? null : group.Trim();
            var url          = $"{ApiUrl}/episodes/{Uri.EscapeDataString(episodeId.Trim())}/sources";
            if (trimmedGroup is not null)
            {
                url += $"?group={Uri.EscapeDataString(trimmedGroup)}";
            }

            using var response = await SendApiGetAsync(url, cancellationToken);

            var       json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc  = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("sources", out var sourcesArr)
                || sourcesArr.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var sources = new List<VideoSource>();
            foreach (var item in sourcesArr.EnumerateArray())
            {
                var fansubName = GetStringProperty(item, "fansubName");
                if (string.IsNullOrWhiteSpace(fansubName))
                {
                    var fansubId = GetStringProperty(item, "fansubId");
                    fansubName = !string.IsNullOrWhiteSpace(fansubId)
                                     ? (fansubId.Length > 8 ? fansubId[..8] : fansubId)
                                     : Name;
                }

                if (trimmedGroup is not null
                    && !string.Equals(fansubName, trimmedGroup, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!item.TryGetProperty("videoUrls", out var videoUrlsArr)
                    || videoUrlsArr.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var subtitles = ParseSubtitles(item);

                foreach (var videoEntry in videoUrlsArr.EnumerateArray())
                {
                    if (videoEntry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var identifier = GetStringProperty(videoEntry, "identifier");
                    var hoster = !string.IsNullOrWhiteSpace(identifier)
                                 && !identifier.Equals("animim", StringComparison.OrdinalIgnoreCase)
                                     ? identifier
                                     : Name;

                    var videoType = ParseVideoType(GetStringProperty(videoEntry, "type"));

                    var added1080 = AddSourceIfValid(sources,
                                                     videoEntry,
                                                     "1080p_url",
                                                     "1080p",
                                                     videoType,
                                                     hoster,
                                                     fansubName,
                                                     subtitles);
                    if (!added1080)
                    {
                        AddSourceIfValid(sources,
                                         videoEntry,
                                         "original_url",
                                         "1080p",
                                         videoType,
                                         hoster,
                                         fansubName,
                                         subtitles);
                    }

                    AddSourceIfValid(sources,
                                     videoEntry,
                                     "720p_url",
                                     "720p",
                                     videoType,
                                     hoster,
                                     fansubName,
                                     subtitles);
                    AddSourceIfValid(sources,
                                     videoEntry,
                                     "480p_url",
                                     "480p",
                                     videoType,
                                     hoster,
                                     fansubName,
                                     subtitles);
                    AddSourceIfValid(sources,
                                     videoEntry,
                                     "360p_url",
                                     "360p",
                                     videoType,
                                     hoster,
                                     fansubName,
                                     subtitles);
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
            _logger.LogError(ex, "GetVideoSourcesAsync failed for episodeId: {EpisodeId}", episodeId);
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendApiGetAsync(string url, CancellationToken cancellationToken)
    {
        var response = await _httpClient.GetAsync(url, cancellationToken);
        try
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new HttpRequestException("Animim hız sınırına takıldı.", null, HttpStatusCode.TooManyRequests);
            }

            response.EnsureSuccessStatusCode();
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static string BuildUserAgent()
    {
        var version = AppInfo.GetVersion();
        if (string.IsNullOrWhiteSpace(version) || version.StartsWith("0.0.0", StringComparison.Ordinal))
        {
            version = "0.0.0-dev";
        }

        return $"Migurdex/{version}";
    }

    private Dictionary<string, string> CreateClientHeaders()
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = _userAgent
        };
    }

    private bool AddSourceIfValid(List<VideoSource> sources,
        JsonElement                                 videoEntry,
        string                                      propertyName,
        string                                      quality,
        VideoType                                   videoType,
        string                                      hoster,
        string                                      fansubName,
        List<Subtitle>?                             subtitles)
    {
        if (!videoEntry.TryGetProperty(propertyName, out var urlProp)
            || urlProp.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var url = urlProp.GetString();
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        sources.Add(new VideoSource
        {
            Url       = url,
            Quality   = quality,
            Type      = videoType,
            Hoster    = hoster,
            Group     = fansubName,
            Headers   = CreateClientHeaders(),
            Subtitles = subtitles is { Count: > 0 } ? new List<Subtitle>(subtitles) : null
        });

        return true;
    }

    private List<Subtitle>? ParseSubtitles(JsonElement sourceEntry)
    {
        if (!sourceEntry.TryGetProperty("assSubtitles", out var subsArr)
            || subsArr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<Subtitle>? result = null;
        foreach (var sub in subsArr.EnumerateArray())
        {
            if (sub.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var url = GetStringProperty(sub, "url");
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var language = GetStringProperty(sub, "language");
            var fileName = GetStringProperty(sub, "fileName");
            var format   = GetSubtitleFormat(url, fileName);

            result ??= new List<Subtitle>();
            result.Add(new Subtitle
            {
                Url      = url,
                Language = string.IsNullOrWhiteSpace(language) ? "tr" : language,
                Label    = !string.IsNullOrWhiteSpace(fileName) ? fileName : "Altyazı",
                Format   = format,
                Headers  = CreateClientHeaders()
            });
        }

        return result;
    }

    private static ContentFormat ParseFormat(string? typeStr)
    {
        if (string.IsNullOrWhiteSpace(typeStr))
        {
            return ContentFormat.Tv;
        }

        return typeStr.Trim().ToUpperInvariant() switch
        {
            "MOVIE"   => ContentFormat.Movie,
            "OVA"     => ContentFormat.Ova,
            "SPECIAL" => ContentFormat.Special,
            _         => ContentFormat.Tv
        };
    }

    private static VideoType ParseVideoType(string? typeStr)
    {
        return string.Equals(typeStr, "hls", StringComparison.OrdinalIgnoreCase)
                   ? VideoType.M3U8
                   : VideoType.Mp4;
    }

    private static string? GetStringProperty(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
                   ? prop.GetString()
                   : null;
    }

    private static string? GetIdStringProperty(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop)
            || prop.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var raw = prop.ValueKind == JsonValueKind.Number
                      ? prop.GetInt64().ToString(CultureInfo.InvariantCulture)
                      : prop.GetString();

        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    private static string GetSubtitleFormat(string url, string? fileName)
    {
        var path = url.Split('?')[0];
        var dot  = path.LastIndexOf('.');
        if (dot >= 0)
        {
            var ext = path[(dot + 1)..].ToLowerInvariant();
            if (ext is "srt" or "vtt" or "ass" or "ssa" or "sub" or "idx" or "smi")
            {
                return ext;
            }
        }

        if (!string.IsNullOrWhiteSpace(fileName))
        {
            var fdot = fileName.LastIndexOf('.');
            if (fdot >= 0)
            {
                var fext = fileName[(fdot + 1)..].ToLowerInvariant();
                if (fext is "srt" or "vtt" or "ass" or "ssa" or "sub" or "idx" or "smi")
                {
                    return fext;
                }
            }
        }

        return "ass";
    }
}
