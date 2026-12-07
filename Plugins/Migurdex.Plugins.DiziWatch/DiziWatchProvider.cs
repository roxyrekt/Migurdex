using Microsoft.Extensions.Logging;
using Migurdex.Shared.Enums;
using Migurdex.Shared.Interfaces;
using Migurdex.Shared.Models;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Migurdex.Plugins.DiziWatch;

public partial class DiziWatchProvider : IAnimeProvider
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/135.0.0.0 Safari/537.36";

    private const int Pbkdf2Iterations = 999;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient                 _httpClient;
    private readonly ILogger<DiziWatchProvider> _logger;

    public DiziWatchProvider(ISharedBridge bridge, ILogger<DiziWatchProvider> logger)
    {
        _logger = logger;

        _httpClient = bridge.CreateHttpClient(o =>
        {
            o.UseCookies        = false;
            o.AllowAutoRedirect = true;
        });

        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language",
                                                                  "tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");
    }

    public string               Name         => "DiziWatch";
    public string               BaseUrl      => "https://diziwatch.app";
    public ProviderType         Type         => ProviderType.Anime | ProviderType.MovieTv;
    public ProviderCapabilities Capabilities => ProviderCapabilities.Search;

    public async Task<List<SearchResult>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var trimmed = query.Trim();
        var primary = PostMjSearchAsync("searchContent", trimmed, cancellationToken);
        var fullText = trimmed.Length >= 2
                           ? PostMjSearchAsync("searchContentFullText", trimmed, cancellationToken)
                           : Task.FromResult<List<MjSearchItemDto>>([]);

        await Task.WhenAll(primary, fullText).ConfigureAwait(false);

        var combined = new List<MjSearchItemDto>(primary.Result.Count + fullText.Result.Count);
        combined.AddRange(primary.Result);
        combined.AddRange(fullText.Result);

        var results = new List<SearchResult>();
        var seen    = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in combined)
        {
            var mapped = MapSearchResult(item);
            if (mapped is null || !seen.Add(mapped.Id))
            {
                continue;
            }

            results.Add(mapped);
        }

        return results;
    }

    public async Task<AnimeDetails> GetDetailsAsync(string animeId, CancellationToken cancellationToken = default)
    {
        var path = ParseTargetPath(animeId);
        if (string.IsNullOrEmpty(path))
        {
            return new AnimeDetails();
        }

        var url = $"{BaseUrl}/{path}";
        using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new AnimeDetails();
        }

        response.EnsureSuccessStatusCode();

        var html    = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var rscText = DecodeNextFlightText(html);
        var jsonLd  = ExtractPrimaryJsonLd(html);

        var title = !string.IsNullOrWhiteSpace(jsonLd?.Name)
                        ? WebUtility.HtmlDecode(jsonLd.Name.Trim())
                        : ExtractHeadingTitle(html);

        var summary = !string.IsNullOrWhiteSpace(jsonLd?.Description)
                          ? WebUtility.HtmlDecode(jsonLd.Description.Trim())
                          : string.Empty;

        var posterUrl = NormalizeImageUrl(jsonLd?.Image);
        var isMovie   = string.Equals(jsonLd?.Type, "Movie", StringComparison.OrdinalIgnoreCase)
                        || path.StartsWith("film/", StringComparison.OrdinalIgnoreCase);

        var details = new AnimeDetails
        {
            Title     = title,
            PosterUrl = posterUrl,
            Summary   = summary,
            Format    = isMovie ? ContentFormat.Movie : ContentFormat.Tv
        };

        var episodes = ParseEpisodesFromRsc(rscText);
        if (episodes.Count == 0 && jsonLd is not null)
        {
            episodes = ParseEpisodesFromJsonLd(jsonLd);
        }

        if (episodes.Count == 0 && isMovie && ExtractPlayerFromRsc(rscText) is not null)
        {
            episodes.Add(new Episode
            {
                Id     = path,
                Title  = "Film",
                Season = 1,
                Number = 1
            });
        }

        details.Episodes = episodes;
        return details;
    }

    public async Task<List<string>> GetGroupsAsync(string episodeId, CancellationToken cancellationToken = default)
    {
        var episodePath = ParseEpisodePath(episodeId);
        if (string.IsNullOrEmpty(episodePath))
        {
            return [];
        }

        var player = await FetchPlayerAsync(episodePath, cancellationToken).ConfigureAwait(false);
        if (player?.Sources is null)
        {
            return [];
        }

        return player.Sources
                     .Select(ResolveSourceLabel)
                     .Where(static g => !string.IsNullOrWhiteSpace(g))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .ToList();
    }

    public async Task<List<VideoSource>> GetVideoSourcesAsync(string episodeId,
        string?                                                      group             = null,
        CancellationToken                                            cancellationToken = default)
    {
        var episodePath = ParseEpisodePath(episodeId);
        if (string.IsNullOrEmpty(episodePath))
        {
            return [];
        }

        var initialPlayer = await FetchPlayerAsync(episodePath, cancellationToken).ConfigureAwait(false);
        if (initialPlayer?.Sources is not { Count: > 0 })
        {
            return [];
        }

        var selectedSources = string.IsNullOrWhiteSpace(group)
                                  ? initialPlayer.Sources
                                  : initialPlayer.Sources
                                                 .Where(s => ResolveSourceLabel(s)
                                                                 .Equals(group.Trim(),
                                                                         StringComparison.OrdinalIgnoreCase))
                                                 .ToList();

        var tasks = selectedSources.Select(src => ResolveSingleSourceAsync(episodePath,
                                                                           initialPlayer,
                                                                           src,
                                                                           cancellationToken));
        var resolved = await Task.WhenAll(tasks).ConfigureAwait(false);
        return resolved.Where(static s => s is not null).Cast<VideoSource>().ToList();
    }

    private async Task<List<MjSearchItemDto>> PostMjSearchAsync(string action,
        string                                                         query,
        CancellationToken                                              cancellationToken)
    {
        try
        {
            var       payload = JsonSerializer.Serialize(new MjRequestDto(action, [query]));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/api/mj")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("Origin", BaseUrl);
            request.Headers.TryAddWithoutValidation("Referer", $"{BaseUrl}/");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("DiziWatch /api/mj ({Action}) returned {Status}", action, response.StatusCode);
                return [];
            }

            var json   = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<MjResponseDto>(json, JsonOptions);
            return parsed is { Ok: true, Result: { Count: > 0 } items } ? items : [];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "DiziWatch search action {Action} failed for {Query}", action, query);
            return [];
        }
    }

    private SearchResult? MapSearchResult(MjSearchItemDto item)
    {
        var usedType = item.UsedType?.Trim() ?? string.Empty;
        if (usedType.StartsWith("Cast", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var isMovie = usedType.Equals("Movies", StringComparison.OrdinalIgnoreCase)
                      || usedType.Equals("MovieSeries", StringComparison.OrdinalIgnoreCase);
        var isSeries = usedType.Equals("Series", StringComparison.OrdinalIgnoreCase);

        if (!isMovie && !isSeries)
        {
            return null;
        }

        var rawSlug = item.UsedSlug?.Trim().Trim('/') ?? string.Empty;
        if (string.IsNullOrEmpty(rawSlug) || string.IsNullOrWhiteSpace(item.ObjectName))
        {
            return null;
        }

        var title    = WebUtility.HtmlDecode(item.ObjectName.Trim());
        var altRaw   = item.ObjectAlternativeName ?? item.ObjectNameAlternative;
        var altTitle = ParseAlternativeTitles(altRaw, title);
        var isAnime  = !string.IsNullOrWhiteSpace(item.ObjectCategories)
                       && item.ObjectCategories.Contains("Animasyon", StringComparison.OrdinalIgnoreCase);

        return new SearchResult
        {
            Id                = rawSlug.Replace('/', '~'),
            Title             = title,
            ProviderName      = Name,
            Type              = isAnime ? ProviderType.Anime : ProviderType.MovieTv,
            Format            = isMovie ? ContentFormat.Movie : ContentFormat.Tv,
            Year              = item.ObjectReleaseYear > 0
                                    ? item.ObjectReleaseYear.Value.ToString(CultureInfo.InvariantCulture)
                                    : null,
            AlternativeTitles = altTitle,
            PosterUrl         = NormalizeImageUrl(item.ObjectPosterUrl),
            Url               = $"{BaseUrl}/{rawSlug}"
        };
    }

    private async Task<PlayerDto?> FetchPlayerAsync(string episodePath, CancellationToken cancellationToken)
    {
        var url = $"{BaseUrl}/{episodePath}";
        using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        var html    = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var rscText = DecodeNextFlightText(html);
        return ExtractPlayerFromRsc(rscText);
    }

    private async Task<VideoSource?> ResolveSingleSourceAsync(string episodePath,
        PlayerDto                                                    initialPlayer,
        PlayerSourceDto                                              sourceEntry,
        CancellationToken                                            cancellationToken)
    {
        PlayerDto? targetPlayer = null;
        var        sourcePath   = ParseEpisodePath(sourceEntry.Href ?? string.Empty);

        if (sourceEntry.On
            || string.IsNullOrEmpty(sourcePath)
            || sourcePath.Equals(episodePath, StringComparison.OrdinalIgnoreCase))
        {
            targetPlayer = initialPlayer;
        }
        else
        {
            targetPlayer = await FetchPlayerAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        }

        if (targetPlayer?.Enc is null || string.IsNullOrEmpty(targetPlayer.Key))
        {
            return null;
        }

        var embedUrl = TryDecryptEmbedUrl(targetPlayer.Enc, targetPlayer.Key);
        if (string.IsNullOrEmpty(embedUrl))
        {
            return null;
        }

        return new VideoSource
        {
            Url      = embedUrl,
            Quality  = NormalizeQuality(sourceEntry.Quality),
            Type     = VideoType.Embed,
            Group    = ResolveSourceLabel(sourceEntry),
            Language = "tr",
            Headers  = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Referer"] = $"{BaseUrl}/",
                ["Origin"]  = BaseUrl
            }
        };
    }

    private static string? TryDecryptEmbedUrl(EncPayloadDto enc, string key)
    {
        if (string.IsNullOrEmpty(enc.Ciphertext)
            || string.IsNullOrEmpty(enc.Iv)
            || string.IsNullOrEmpty(enc.Salt))
        {
            return null;
        }

        try
        {
            var saltBytes = Convert.FromHexString(enc.Salt);
            var ivBytes   = Convert.FromHexString(enc.Iv);
            var cipher    = Convert.FromBase64String(enc.Ciphertext.Replace("\\/", "/", StringComparison.Ordinal));
            var derived   = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(key),
                                                      saltBytes,
                                                      Pbkdf2Iterations,
                                                      HashAlgorithmName.SHA512,
                                                      outputLength: 32);

            using var aes = Aes.Create();
            aes.Key     = derived;
            aes.IV      = ivBytes;
            aes.Mode    = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;

            using var decryptor = aes.CreateDecryptor();
            var       plain     = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
            var       decoded   = Encoding.UTF8.GetString(plain).Trim();

            if (string.IsNullOrEmpty(decoded))
            {
                return null;
            }

            if (decoded.StartsWith("//", StringComparison.Ordinal))
            {
                decoded = $"https:{decoded}";
            }
            else if (decoded.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                decoded = $"https://{decoded["http://".Length..]}";
            }

            return Uri.TryCreate(decoded, UriKind.Absolute, out _) ? decoded : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private List<Episode> ParseEpisodesFromRsc(string rscText)
    {
        var episodes = new List<Episode>();
        var idx      = rscText.IndexOf("\"seasons\":[", StringComparison.Ordinal);
        if (idx < 0)
        {
            return episodes;
        }

        var arrayJson = ExtractBalancedBracketBlock(rscText, idx + "\"seasons\":".Length, '[', ']');
        if (string.IsNullOrEmpty(arrayJson))
        {
            return episodes;
        }

        List<RscSeasonDto>? seasons;
        try
        {
            seasons = JsonSerializer.Deserialize<List<RscSeasonDto>>(arrayJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "failed to deserialize DiziWatch RSC seasons");
            return episodes;
        }

        if (seasons is null)
        {
            return episodes;
        }

        var seen = new HashSet<(int Season, double Number)>();
        foreach (var season in seasons.OrderBy(static s => s.No))
        {
            if (season.Episodes is null)
            {
                continue;
            }

            foreach (var ep in season.Episodes.OrderBy(static e => e.Number))
            {
                var href = ep.Href?.Trim().TrimStart('/') ?? string.Empty;
                if (string.IsNullOrEmpty(href) || !seen.Add((season.No, ep.Number)))
                {
                    continue;
                }

                episodes.Add(new Episode
                {
                    Id     = href,
                    Season = season.No,
                    Number = ep.Number,
                    Title  = CleanEpisodeTitle(ep.Title, ep.Number)
                });
            }
        }

        return episodes;
    }

    private static List<Episode> ParseEpisodesFromJsonLd(DiziWatchJsonLd jsonLd)
    {
        var episodes = new List<Episode>();
        if (jsonLd.ContainsSeason is not { ValueKind: JsonValueKind.Object or JsonValueKind.Array } rawSeasons)
        {
            return episodes;
        }

        IEnumerable<JsonElement> seasonElements = rawSeasons.ValueKind == JsonValueKind.Array
                                                      ? rawSeasons.EnumerateArray()
                                                      : [rawSeasons];

        foreach (var seasonEl in seasonElements)
        {
            var seasonNo = seasonEl.TryGetProperty("seasonNumber", out var snProp) && snProp.TryGetInt32(out var sn)
                               ? sn
                               : 1;

            if (!seasonEl.TryGetProperty("episode", out var epArray) || epArray.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var epEl in epArray.EnumerateArray())
            {
                var epUrl = epEl.TryGetProperty("url", out var uProp) ? uProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(epUrl) || !Uri.TryCreate(epUrl, UriKind.Absolute, out var uri))
                {
                    continue;
                }

                var epNum = epEl.TryGetProperty("episodeNumber", out var enProp)
                            && enProp.TryGetDouble(out var parsedNum)
                                ? parsedNum
                                : 0;
                if (epNum <= 0)
                {
                    continue;
                }

                var name = epEl.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                episodes.Add(new Episode
                {
                    Id     = uri.AbsolutePath.Trim('/'),
                    Season = seasonNo,
                    Number = epNum,
                    Title  = CleanEpisodeTitle(name, epNum)
                });
            }
        }

        return episodes;
    }

    private PlayerDto? ExtractPlayerFromRsc(string rscText)
    {
        var idx = rscText.IndexOf("\"player\":{", StringComparison.Ordinal);
        if (idx < 0)
        {
            return null;
        }

        var playerJson = ExtractBalancedBracketBlock(rscText, idx + "\"player\":".Length, '{', '}');
        if (string.IsNullOrEmpty(playerJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PlayerDto>(playerJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "failed to parse DiziWatch RSC player object");
            return null;
        }
    }

    private DiziWatchJsonLd? ExtractPrimaryJsonLd(string html)
    {
        foreach (Match match in JsonLdRegex().Matches(html))
        {
            var raw = match.Groups["json"].Value.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                continue;
            }

            try
            {
                var doc = JsonSerializer.Deserialize<DiziWatchJsonLd>(raw, JsonOptions);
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

    private static string DecodeNextFlightText(string html)
    {
        var sb = new StringBuilder();
        foreach (Match match in NextFlightRegex().Matches(html))
        {
            var rawString = match.Groups["raw"].Value;
            try
            {
                var decoded = JsonSerializer.Deserialize<string>($"\"{rawString}\"");
                if (!string.IsNullOrEmpty(decoded))
                {
                    sb.Append(decoded);
                    sb.Append('\n');
                }
            }
            catch (JsonException)
            {
                sb.Append(rawString.Replace("\\\"", "\"", StringComparison.Ordinal));
                sb.Append('\n');
            }
        }

        return sb.ToString();
    }

    private static string? ExtractBalancedBracketBlock(string text, int startIndex, char openChar, char closeChar)
    {
        if (startIndex < 0 || startIndex >= text.Length || text[startIndex] != openChar)
        {
            return null;
        }

        var depth    = 0;
        var inString = false;
        var escaped  = false;

        for (var i = startIndex; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == openChar)
            {
                depth++;
            }
            else if (ch == closeChar)
            {
                depth--;
                if (depth == 0)
                {
                    return text[startIndex..(i + 1)];
                }
            }
        }

        return null;
    }

    private static string ParseTargetPath(string animeId)
    {
        var input = animeId.Trim();
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri))
        {
            input = uri.AbsolutePath;
        }

        input = input.Trim('/').Replace('~', '/');
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        if (input.StartsWith("dizi/", StringComparison.OrdinalIgnoreCase)
            || input.StartsWith("film/", StringComparison.OrdinalIgnoreCase))
        {
            return input;
        }

        return $"dizi/{input}";
    }

    private static string ParseEpisodePath(string episodeId)
    {
        var input = episodeId.Trim();
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri))
        {
            input = uri.PathAndQuery;
        }

        return input.TrimStart('/');
    }

    private static List<string> ParseAlternativeTitles(string? raw, string primaryTitle)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primaryTitle };
        var list = new List<string>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var clean = WebUtility.HtmlDecode(part.Trim());
            if (!string.IsNullOrWhiteSpace(clean) && seen.Add(clean))
            {
                list.Add(clean);
            }
        }

        return list;
    }

    private static string? NormalizeImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        const string ampMarker = ".cdn.ampproject.org/i/s/";
        var          ampIndex  = trimmed.IndexOf(ampMarker, StringComparison.OrdinalIgnoreCase);
        if (ampIndex >= 0)
        {
            return $"https://{trimmed[(ampIndex + ampMarker.Length)..]}";
        }

        return trimmed.StartsWith('/') ? $"https://diziwatch.app{trimmed}" : trimmed;
    }

    private static string ExtractHeadingTitle(string html)
    {
        var match = H1Regex().Match(html);
        return match.Success
                   ? WebUtility.HtmlDecode(HtmlTagRegex().Replace(match.Groups[1].Value, string.Empty).Trim())
                   : string.Empty;
    }

    private static string ResolveSourceLabel(PlayerSourceDto source)
    {
        var label = string.IsNullOrWhiteSpace(source.Label)
                        ? "DizihitTV"
                        : WebUtility.HtmlDecode(source.Label.Trim());
        var dotIdx = label.IndexOf('·');
        if (dotIdx > 0)
        {
            var prefix = label[..dotIdx].Trim();
            if (!string.IsNullOrEmpty(prefix))
            {
                return prefix;
            }
        }

        return label;
    }

    private static string NormalizeQuality(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality))
        {
            return "Auto";
        }

        var trimmed = quality.Trim();
        return trimmed.EndsWith('P') ? $"{trimmed[..^1]}p" : trimmed;
    }

    private static string CleanEpisodeTitle(string? rawTitle, double episodeNumber)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return $"{episodeNumber.ToString("0.##", CultureInfo.InvariantCulture)}. Bölüm";
        }

        return WebUtility.HtmlDecode(rawTitle.Trim());
    }

    [GeneratedRegex(@"self\.__next_f\.push\(\[1,""(?<raw>(?:[^""\\]|\\.)*)""\]\)", RegexOptions.Singleline)]
    private static partial Regex NextFlightRegex();

    [GeneratedRegex(@"<script\b[^>]*\btype\s*=\s*[""']application/ld\+json[""'][^>]*>(?<json>.*?)</script>",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex JsonLdRegex();

    [GeneratedRegex(@"<h1\b[^>]*>(.*?)</h1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex H1Regex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    private sealed record MjRequestDto(
        [property: JsonPropertyName("action")] string Action,
        [property: JsonPropertyName("params")] string[] Params);

    private sealed class MjResponseDto
    {
        public bool                   Ok     { get; set; }
        public List<MjSearchItemDto>? Result { get; set; }
    }

    private sealed class MjSearchItemDto
    {
        [JsonPropertyName("object_id")]
        public int ObjectId { get; set; }

        [JsonPropertyName("used_slug")]
        public string? UsedSlug { get; set; }

        [JsonPropertyName("used_type")]
        public string? UsedType { get; set; }

        [JsonPropertyName("object_name")]
        public string? ObjectName { get; set; }

        [JsonPropertyName("object_alternative_name")]
        public string? ObjectAlternativeName { get; set; }

        [JsonPropertyName("object_name_alternative")]
        public string? ObjectNameAlternative { get; set; }

        [JsonPropertyName("object_release_year")]
        public int? ObjectReleaseYear { get; set; }

        [JsonPropertyName("object_categories")]
        public string? ObjectCategories { get; set; }

        [JsonPropertyName("object_poster_url")]
        public string? ObjectPosterUrl { get; set; }
    }

    private sealed class RscSeasonDto
    {
        public int                 Id       { get; set; }
        public int                 No       { get; set; }
        public string?             Label    { get; set; }
        public string?             Href     { get; set; }
        public List<RscEpisodeDto>? Episodes { get; set; }
    }

    private sealed class RscEpisodeDto
    {
        public int     Id    { get; set; }
        [JsonPropertyName("n")]
        public double  Number { get; set; }
        public string? Title { get; set; }
        public string? Href  { get; set; }
    }

    private sealed class PlayerDto
    {
        public string?                Kind    { get; set; }
        public List<PlayerSourceDto>? Sources { get; set; }
        public string?                Language { get; set; }
        public bool                   Dub     { get; set; }
        public EncPayloadDto?         Enc     { get; set; }

        [JsonPropertyName("k")]
        public string? Key { get; set; }
    }

    private sealed class PlayerSourceDto
    {
        public string? Label   { get; set; }
        public string? Quality { get; set; }
        public string? Href    { get; set; }
        public bool    On      { get; set; }
        public bool    Dub     { get; set; }
    }

    private sealed class EncPayloadDto
    {
        public string? Ciphertext { get; set; }
        public string? Iv         { get; set; }
        public string? Salt       { get; set; }
    }

    private sealed class DiziWatchJsonLd
    {
        [JsonPropertyName("@type")]
        public string? Type { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("image")]
        public string? Image { get; set; }

        [JsonPropertyName("containsSeason")]
        public JsonElement? ContainsSeason { get; set; }
    }
}
