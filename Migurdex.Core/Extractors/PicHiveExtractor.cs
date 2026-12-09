using Jint;
using Microsoft.Extensions.Logging;
using Migurdex.Shared.Enums;
using Migurdex.Shared.Infrastructure;
using Migurdex.Shared.Interfaces;
using Migurdex.Shared.Models;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Migurdex.Core.Extractors;

public partial class PicHiveExtractor : IExtractor
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/135.0.0.0 Safari/537.36";

    private const string DefaultGateSalt     = "m2CaZHVqB7";
    private const string Base36Alphabet      = "0123456789abcdefghijklmnopqrstuvwxyz";
    private const int    MaxPowIterations    = 10_000_000;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient                _httpClient;
    private readonly ILogger<PicHiveExtractor> _logger;
    private readonly M3U8PlaylistExtractor     _m3U8Extractor;

    public PicHiveExtractor(M3U8PlaylistExtractor m3U8Extractor, ISharedBridge bridge)
    {
        _httpClient    = bridge.CreateHttpClient(o => o.AllowAutoRedirect = true);
        _m3U8Extractor = m3U8Extractor;
        _logger        = bridge.CreateLogger<PicHiveExtractor>();
    }

    public string Name => "PicHive";

    public bool CanExtract(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Host.Equals("pichive.online", StringComparison.OrdinalIgnoreCase)
               || uri.Host.EndsWith(".pichive.online", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<List<VideoSource>> ExtractAsync(string url,
        IDictionary<string, string>?                         headers           = null,
        CancellationToken                                    cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var embedUri))
        {
            return [];
        }

        var userAgent = FindHeaderValue(headers, "User-Agent") ?? DefaultUserAgent;
        var referer   = headers.GetReferer() ?? "https://diziwatch.app/";

        using var request = new HttpRequestMessage(HttpMethod.Get, embedUri);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.TryAddWithoutValidation("Accept",
                                                "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        request.Headers.TryAddWithoutValidation("Accept-Language", "tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");
        request.Headers.TryAddWithoutValidation("Referer", referer);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("PicHive embed request failed: {StatusCode} for {Url}",
                               response.StatusCode,
                               url);
            return [];
        }

        var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(html))
        {
            return [];
        }

        var effectiveUri  = response.RequestMessage?.RequestUri ?? embedUri;
        var hostOrigin    = $"{effectiveUri.Scheme}://{effectiveUri.Authority}";
        var hostReferer   = $"{hostOrigin}/";
        var streamHeaders = BuildStreamHeaders(hostReferer, hostOrigin, userAgent);

        if (TryExtractNpConfig(html, out var npConfig))
        {
            return await ExtractFromNpConfigAsync(html,
                                                  npConfig!,
                                                  hostReferer,
                                                  streamHeaders,
                                                  cancellationToken).ConfigureAwait(false);
        }

        var openMatch = OpenPlayerRegex().Match(html);
        if (openMatch.Success)
        {
            return await ExtractFromLegacySource2Async(effectiveUri,
                                                       openMatch.Groups["playlist"].Value,
                                                       streamHeaders,
                                                       cancellationToken).ConfigureAwait(false);
        }

        _logger.LogWarning("PicHive embed contained neither NP_CONFIG nor openPlayer for {Url}", url);
        return [];
    }

    internal static bool TryExtractNpConfig(string html, out NpConfigDto? config)
    {
        config = null;
        var match = NpConfigPrefixRegex().Match(html);
        if (!match.Success)
        {
            return false;
        }

        var json = ExtractBalancedJsonObject(html, match.Index + match.Length - 1);
        if (string.IsNullOrEmpty(json))
        {
            return false;
        }

        try
        {
            config = JsonSerializer.Deserialize<NpConfigDto>(json, JsonOptions);
            return config is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string? TryExtractGateSalt(string html)
    {
        var gateMatch = NpGateCharCodeRegex().Match(html);
        if (!gateMatch.Success)
        {
            return null;
        }

        var parts = gateMatch.Groups["codes"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return null;
        }

        var chars = new char[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
                || code is < 0 or > char.MaxValue)
            {
                return null;
            }

            chars[i] = (char) code;
        }

        return new string(chars);
    }

    public static string SolveNpGatePow(string seed, int bits = 12, string? salt = null)
    {
        if (string.IsNullOrEmpty(seed))
        {
            return string.Empty;
        }

        var effectiveBits = bits is > 0 and <= 31 ? bits : 12;
        var mask          = (1u << effectiveBits) - 1u;
        var effectiveSalt = string.IsNullOrEmpty(salt) ? DefaultGateSalt : salt;
        var prefix        = $"{seed}:{effectiveSalt}:";

        var prefixLen = Encoding.UTF8.GetByteCount(prefix);
        Span<byte> hash      = stackalloc byte[32];
        Span<byte> stackBuf  = stackalloc byte[256];

        for (var i = 0; i < MaxPowIterations; i++)
        {
            var token     = ToBase36(i);
            var byteCount = prefixLen + token.Length;
            var input     = byteCount <= stackBuf.Length ? stackBuf[..byteCount] : new byte[byteCount];
            var written   = Encoding.UTF8.GetBytes(prefix, input);
            Encoding.ASCII.GetBytes(token, input[written..]);

            SHA256.HashData(input, hash);
            var lastWord = BinaryPrimitives.ReadUInt32BigEndian(hash[28..]);
            if ((lastWord & mask) == 0)
            {
                return token;
            }
        }

        return string.Empty;
    }

    public static string SolvePrefixPow(string seed, int bits = 12)
    {
        if (string.IsNullOrEmpty(seed))
        {
            return string.Empty;
        }

        var effectiveBits = bits is > 0 and <= 31 ? bits : 12;
        var shift         = 32 - effectiveBits;
        var prefix        = $"{seed}:";

        var prefixLen = Encoding.UTF8.GetByteCount(prefix);
        Span<byte> hash      = stackalloc byte[32];
        Span<byte> stackBuf  = stackalloc byte[256];

        for (var i = 0; i < MaxPowIterations; i++)
        {
            var token     = i.ToString(CultureInfo.InvariantCulture);
            var byteCount = prefixLen + token.Length;
            var input     = byteCount <= stackBuf.Length ? stackBuf[..byteCount] : new byte[byteCount];
            var written   = Encoding.UTF8.GetBytes(prefix, input);
            Encoding.ASCII.GetBytes(token, input[written..]);

            SHA256.HashData(input, hash);
            var firstWord = BinaryPrimitives.ReadUInt32BigEndian(hash[..4]);
            if ((firstWord >> shift) == 0)
            {
                return token;
            }
        }

        return string.Empty;
    }

    internal static string AppendPowParam(string url, string powToken)
    {
        if (string.IsNullOrEmpty(powToken) || url.Contains("&p=", StringComparison.OrdinalIgnoreCase)
            || url.Contains("?p=", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        var separator = url.Contains('?') ? '&' : '?';
        return $"{url}{separator}p={Uri.EscapeDataString(powToken)}";
    }

    internal static bool TrySolveNpGateFromHtml(string html,
        string                                         seed,
        out string                                     powToken,
        CancellationToken                              cancellationToken = default)
    {
        powToken = string.Empty;
        if (string.IsNullOrEmpty(html) || string.IsNullOrEmpty(seed))
        {
            return false;
        }

        var gateScript = TryExtractNpGateFunction(html) ?? TryExtractNpGateScriptBlock(html);
        if (string.IsNullOrWhiteSpace(gateScript))
        {
            return false;
        }

        try
        {
            var engine = new Engine(opts => opts
                                            .TimeoutInterval(TimeSpan.FromSeconds(10))
                                            .MaxStatements(10_000_000)
                                            .LimitRecursion(32)
                                            .LimitMemory(16 * 1024 * 1024)
                                            .CancellationToken(cancellationToken));

            engine.Execute("var window = {};");
            engine.SetValue("atob",
                            new Func<string, string>(b64 => Encoding.Latin1.GetString(Convert.FromBase64String(b64))));
            engine.Execute(gateScript);

            if (!engine.Evaluate("typeof window.NP_GATE === 'function'").AsBoolean())
            {
                return false;
            }

            engine.SetValue("__seed", seed);
            engine.SetValue("__hash", new Func<string, int[]>(ComputeNpSha256Words));

            var result = engine.Evaluate("String(window.NP_GATE(__seed, __hash) || '')").AsString();
            if (string.IsNullOrEmpty(result))
            {
                return false;
            }

            powToken = result;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static int[] ComputeNpSha256Words(string input)
    {
        var len = input.Length;
        var buf = len <= 256 ? stackalloc byte[len] : new byte[len];
        for (var i = 0; i < len; i++)
        {
            buf[i] = (byte) input[i];
        }

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buf, hash);
        return
        [
            BinaryPrimitives.ReadInt32BigEndian(hash[0..4]),
            BinaryPrimitives.ReadInt32BigEndian(hash[4..8]),
            BinaryPrimitives.ReadInt32BigEndian(hash[8..12]),
            BinaryPrimitives.ReadInt32BigEndian(hash[12..16]),
            BinaryPrimitives.ReadInt32BigEndian(hash[16..20]),
            BinaryPrimitives.ReadInt32BigEndian(hash[20..24]),
            BinaryPrimitives.ReadInt32BigEndian(hash[24..28]),
            BinaryPrimitives.ReadInt32BigEndian(hash[28..32])
        ];
    }

    internal static string? TryExtractNpGateFunction(string html)
    {
        var match = NpGateFunctionPrefixRegex().Match(html);
        if (!match.Success)
        {
            return null;
        }

        var openBraceIndex = match.Index + match.Length - 1;
        var body           = ExtractBalancedJsBlock(html, openBraceIndex);
        if (string.IsNullOrEmpty(body))
        {
            return null;
        }

        var prefix = html[match.Index..openBraceIndex];
        return $"{prefix}{body};";
    }

    private static string? TryExtractNpGateScriptBlock(string html)
    {
        foreach (Match match in ScriptTagRegex().Matches(html))
        {
            var body = match.Groups["body"].Value;
            if (body.Contains("window.NP_GATE", StringComparison.Ordinal))
            {
                return body;
            }
        }

        return null;
    }

    private async Task<List<VideoSource>> ExtractFromNpConfigAsync(string html,
        NpConfigDto                                                       config,
        string                                                            hostReferer,
        Dictionary<string, string>                                        streamHeaders,
        CancellationToken                                                 cancellationToken)
    {
        var powToken = string.Empty;
        if (!string.IsNullOrEmpty(config.Gate?.Nonce))
        {
            var hasNpGate = html.Contains("window.NP_GATE", StringComparison.Ordinal);
            var gateBits  = config.Gate.Bits is > 0 ? config.Gate.Bits.Value : 12;
            if (hasNpGate)
            {
                if (!TrySolveNpGateFromHtml(html, config.Gate.Nonce, out powToken, cancellationToken))
                {
                    _logger.LogWarning("PicHive dynamic NP_GATE evaluation failed, falling back to legacy PoW solver");
                    powToken = SolveNpGatePow(config.Gate.Nonce, gateBits, TryExtractGateSalt(html));
                }
            }
            else
            {
                powToken = SolvePrefixPow(config.Gate.Nonce, gateBits);
            }
        }

        var subtitles = BuildSubtitles(config.Subtitles, powToken, hostReferer, streamHeaders);
        var sources   = new List<VideoSource>();

        if (config.Sources is null)
        {
            return sources;
        }

        foreach (var entry in config.Sources)
        {
            if (string.IsNullOrWhiteSpace(entry.Master))
            {
                continue;
            }

            var masterUrl = AppendPowParam(NormalizeUrl(entry.Master.Trim(), hostReferer), powToken);
            var extracted = await _m3U8Extractor
                                  .ExtractAsync(masterUrl, streamHeaders, cancellationToken, _httpClient)
                                  .ConfigureAwait(false);

            if (extracted.Count > 0)
            {
                foreach (var src in extracted)
                {
                    src.Headers   = new Dictionary<string, string>(streamHeaders, StringComparer.OrdinalIgnoreCase);
                    src.Hoster    = Name;
                    src.Subtitles = subtitles is { Count: > 0 } ? subtitles : src.Subtitles;
                    sources.Add(src);
                }
            }
            else
            {
                _logger.LogWarning("PicHive M3U8 extraction returned no sources for {Url}", masterUrl);
                sources.Add(new VideoSource
                {
                    Url       = masterUrl,
                    Quality   = "Auto",
                    Type      = VideoType.M3U8,
                    Hoster    = Name,
                    Headers   = new Dictionary<string, string>(streamHeaders, StringComparer.OrdinalIgnoreCase),
                    Subtitles = subtitles is { Count: > 0 } ? subtitles : null
                });
            }
        }

        return sources;
    }

    private async Task<List<VideoSource>> ExtractFromLegacySource2Async(Uri embedUri,
        string                                                            playlistToken,
        Dictionary<string, string>                                        streamHeaders,
        CancellationToken                                                 cancellationToken)
    {
        var source2Uri = new Uri(embedUri, $"source2.php?v={Uri.EscapeDataString(playlistToken)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, source2Uri);
        request.Headers.TryAddWithoutValidation("User-Agent", streamHeaders["User-Agent"]);
        request.Headers.TryAddWithoutValidation("Referer", embedUri.AbsoluteUri);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("PicHive source2.php failed: {StatusCode} for {Url}",
                               response.StatusCode,
                               source2Uri);
            return [];
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        LegacySource2Dto? payload;
        try
        {
            payload = JsonSerializer.Deserialize<LegacySource2Dto>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "failed to parse PicHive source2.php JSON");
            return [];
        }

        if (payload?.Playlist is null)
        {
            return [];
        }

        var hostReferer = $"{embedUri.Scheme}://{embedUri.Authority}/";
        var sources     = new List<VideoSource>();

        foreach (var item in payload.Playlist)
        {
            if (item.Sources is null)
            {
                continue;
            }

            foreach (var rawSource in item.Sources)
            {
                if (string.IsNullOrWhiteSpace(rawSource.File))
                {
                    continue;
                }

                var normalized = NormalizeUrl(rawSource.File.Trim(), hostReferer)
                    .Replace("m.php", "master.m3u8", StringComparison.OrdinalIgnoreCase);

                var extracted = await _m3U8Extractor
                                      .ExtractAsync(normalized, streamHeaders, cancellationToken, _httpClient)
                                      .ConfigureAwait(false);

                if (extracted.Count > 0)
                {
                    foreach (var src in extracted)
                    {
                        src.Headers = new Dictionary<string, string>(streamHeaders, StringComparer.OrdinalIgnoreCase);
                        src.Hoster  = Name;
                        sources.Add(src);
                    }
                }
                else
                {
                    sources.Add(new VideoSource
                    {
                        Url     = normalized,
                        Quality = "Auto",
                        Type    = VideoType.M3U8,
                        Hoster  = Name,
                        Headers = new Dictionary<string, string>(streamHeaders, StringComparer.OrdinalIgnoreCase)
                    });
                }
            }
        }

        return sources;
    }

    internal static List<Subtitle>? BuildSubtitles(List<NpSubtitleDto>? rawSubs,
        string                                                          powToken,
        string                                                          hostReferer,
        Dictionary<string, string>?                                     streamHeaders = null)
    {
        if (rawSubs is null or { Count: 0 })
        {
            return null;
        }

        var result = new List<Subtitle>();
        foreach (var sub in rawSubs)
        {
            if (string.IsNullOrWhiteSpace(sub.Url))
            {
                continue;
            }

            var subUrl = AppendPowParam(NormalizeUrl(sub.Url.Trim(), hostReferer), powToken);
            result.Add(new Subtitle
            {
                Url      = subUrl,
                Language = string.IsNullOrWhiteSpace(sub.Lang) ? "und" : sub.Lang.Trim(),
                Label    = string.IsNullOrWhiteSpace(sub.Label) ? sub.Lang ?? string.Empty : sub.Label.Trim(),
                Format   = subUrl.Contains(".srt", StringComparison.OrdinalIgnoreCase) ? "srt" : "vtt",
                Headers  = streamHeaders is { Count: > 0 }
                               ? new Dictionary<string, string>(streamHeaders, StringComparer.OrdinalIgnoreCase)
                               : null
            });
        }

        return result.Count > 0 ? result : null;
    }

    private static string? FindHeaderValue(IDictionary<string, string>? headers, string name)
    {
        if (headers is null)
        {
            return null;
        }

        foreach (var (key, value) in headers)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    private static Dictionary<string, string> BuildStreamHeaders(string hostReferer,
        string                                                          hostOrigin,
        string                                                          userAgent)
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"]    = hostReferer,
            ["Origin"]     = hostOrigin,
            ["User-Agent"] = userAgent
        };
    }

    private static string NormalizeUrl(string url, string hostReferer)
    {
        if (url.StartsWith("//", StringComparison.Ordinal))
        {
            return $"https:{url}";
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            return url;
        }

        return Uri.TryCreate(new Uri(hostReferer), url, out var resolved) ? resolved.AbsoluteUri : url;
    }

    private static string ToBase36(int value)
    {
        if (value == 0)
        {
            return "0";
        }

        Span<char> buffer = stackalloc char[16];
        var        index  = buffer.Length;
        var        n      = (uint) value;
        while (n > 0)
        {
            buffer[--index] = Base36Alphabet[(int) (n % 36)];
            n /= 36;
        }

        return new string(buffer[index..]);
    }

    private static string? ExtractBalancedJsonObject(string text, int openBraceIndex)
    {
        if (openBraceIndex < 0 || openBraceIndex >= text.Length || text[openBraceIndex] != '{')
        {
            return null;
        }

        var depth    = 0;
        var inString = false;
        var escaped  = false;

        for (var i = openBraceIndex; i < text.Length; i++)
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
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return text[openBraceIndex..(i + 1)];
                }
            }
        }

        return null;
    }

    private static string? ExtractBalancedJsBlock(string text, int openBraceIndex)
    {
        if (openBraceIndex < 0 || openBraceIndex >= text.Length || text[openBraceIndex] != '{')
        {
            return null;
        }

        var depth     = 0;
        var quoteChar = '\0';
        var escaped   = false;

        for (var i = openBraceIndex; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoteChar != '\0')
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == quoteChar)
                {
                    quoteChar = '\0';
                }

                continue;
            }

            if (ch is '"' or '\'' or '`')
            {
                quoteChar = ch;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return text[openBraceIndex..(i + 1)];
                }
            }
        }

        return null;
    }

    [GeneratedRegex(@"window\.NP_CONFIG\s*=\s*\{", RegexOptions.IgnoreCase)]
    private static partial Regex NpConfigPrefixRegex();

    [GeneratedRegex(@"window\.NP_GATE\s*=\s*(?:function\s*\([^)]*\)|\([^)]*\)\s*=>)\s*\{",
                    RegexOptions.IgnoreCase)]
    private static partial Regex NpGateFunctionPrefixRegex();

    [GeneratedRegex(@"<script\b[^>]*>(?<body>[\s\S]*?)</script>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptTagRegex();

    [GeneratedRegex(@"window\.NP_GATE[\s\S]{0,200}?String\.fromCharCode\((?<codes>[0-9,\s]+)\)",
                    RegexOptions.IgnoreCase)]
    private static partial Regex NpGateCharCodeRegex();

    [GeneratedRegex(@"openPlayer\s*\(\s*['""](?<playlist>[^'""]+)['""]", RegexOptions.IgnoreCase)]
    private static partial Regex OpenPlayerRegex();

    internal sealed class NpConfigDto
    {
        public string?              Id        { get; set; }
        public List<NpSourceDto>?   Sources   { get; set; }
        public List<NpSubtitleDto>? Subtitles { get; set; }
        public NpGateDto?           Gate      { get; set; }
    }

    internal sealed class NpSourceDto
    {
        public string? Title  { get; set; }
        public string? Kind   { get; set; }
        public string? Master { get; set; }
    }

    internal sealed class NpSubtitleDto
    {
        public string? Label { get; set; }
        public string? Lang  { get; set; }
        public string? Url   { get; set; }
    }

    internal sealed class NpGateDto
    {
        [JsonPropertyName("n")]
        public string? Nonce { get; set; }

        [JsonPropertyName("b")]
        public int? Bits { get; set; }
    }

    private sealed class LegacySource2Dto
    {
        public bool                    State    { get; set; }
        public bool                    Expired  { get; set; }
        public List<LegacyItemDto>?    Playlist { get; set; }
    }

    private sealed class LegacyItemDto
    {
        public List<LegacyStreamDto>? Sources { get; set; }
    }

    private sealed class LegacyStreamDto
    {
        public string? File  { get; set; }
        public string? Title { get; set; }
        public string? Type  { get; set; }
    }
}
