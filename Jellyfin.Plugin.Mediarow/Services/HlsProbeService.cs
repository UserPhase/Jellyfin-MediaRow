using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Mediarow.Api;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Service for probing HLS streams to extract duration information.
/// Parses m3u8 playlists to sum segment durations.
/// </summary>
public partial class HlsProbeService : IHlsProbeService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<HlsProbeService> _logger;

    private const string CachePrefix = "hls_duration:";
    private static readonly TimeSpan SuccessCacheDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan FailureCacheDuration = TimeSpan.FromMinutes(5);

    // Ticks per second (100-nanosecond intervals)
    private const long TicksPerSecond = 10_000_000;

    public HlsProbeService(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<HlsProbeService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<long?> GetHlsDurationTicksAsync(string hlsUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(hlsUrl))
        {
            return null;
        }

        // Don't probe URLs that look like they might have one-time tokens
        // These patterns suggest dynamic/session-based URLs that shouldn't be probed
        if (LooksLikeOneTimeTokenUrl(hlsUrl))
        {
            _logger.LogDebug("[HlsProbeService] Skipping probe for {Host} with potential one-time token", HostOf(hlsUrl));
            return null;
        }

        var cacheKey = $"{CachePrefix}{hlsUrl}";

        // Check cache first
        if (_cache.TryGetValue<long?>(cacheKey, out var cachedDuration))
        {
            _logger.LogDebug("[HlsProbeService] Cache hit for HLS duration on {Host}", HostOf(hlsUrl));
            return cachedDuration;
        }

        try
        {
            _logger.LogDebug("[HlsProbeService] Probing HLS playlist on {Host}", HostOf(hlsUrl));

            var duration = await ProbePlaylistAsync(hlsUrl, cancellationToken);

            if (duration.HasValue)
            {
                var ticks = (long)(duration.Value * TicksPerSecond);
                _cache.Set(cacheKey, (long?)ticks, SuccessCacheDuration);
                _logger.LogDebug("[HlsProbeService] Probed HLS duration: {Duration}s ({Ticks} ticks) on {Host}",
                    duration.Value, ticks, HostOf(hlsUrl));
                return ticks;
            }

            // Cache null result with shorter duration
            _cache.Set(cacheKey, (long?)null, FailureCacheDuration);
            _logger.LogDebug("[HlsProbeService] Could not determine HLS duration on {Host}", HostOf(hlsUrl));
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[HlsProbeService] Error probing HLS playlist on {Host} ({ErrorType})", HostOf(hlsUrl), ex.GetType().Name);
            _cache.Set(cacheKey, (long?)null, FailureCacheDuration);
            return null;
        }
    }

    /// <summary>
    /// Check if URL contains patterns that suggest one-time or session-based tokens.
    /// We should not probe these as it may invalidate the URL for actual playback.
    /// </summary>
    internal static bool LooksLikeOneTimeTokenUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return false;
        }

        // Common patterns for one-time tokens or session URLs
        // These are often found in CDNs or stream hosts with signed URLs, etc.
        var suspiciousPatterns = new[]
        {
            "token=",
            "auth=",
            "sig=",
            "signature=",
            "expires=",
            "exp=",
            "X-Amz-",  // AWS signed URLs
            "st=",     // Start time tokens
            "e=",      // Expiry tokens
            "/dl/",    // Download links (often one-time)
            "apikey=",
            "key=",
        };

        foreach (var pattern in suspiciousPatterns)
        {
            if (url.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<double?> ProbePlaylistAsync(string url, CancellationToken cancellationToken)
    {
        if (!OutboundHttpSecurity.TryValidateUri(url, out var initialUri))
        {
            _logger.LogDebug("[HlsProbeService] Rejected invalid or blocked playlist URL on {Host}", HostOf(url));
            return null;
        }

        using var client = _httpClientFactory.CreateClient(OutboundHttpSecurity.ProbeClientName);
        client.Timeout = Timeout.InfiniteTimeSpan;

        // Use a HEAD request first to check content type without consuming the URL
        try
        {
            var (headResponse, _) = await OutboundHttpSecurity.SendWithValidatedRedirectsAsync(
                client,
                initialUri,
                (uri, _) => new HttpRequestMessage(HttpMethod.Head, uri),
                TimeSpan.FromSeconds(10),
                cancellationToken).ConfigureAwait(false);

            using (headResponse)
            {
                if (!headResponse.IsSuccessStatusCode)
                {
                    _logger.LogDebug("[HlsProbeService] HEAD request failed with {StatusCode} on {Host}",
                        (int)headResponse.StatusCode, HostOf(url));
                    return null;
                }

                // Check content type - should be application/vnd.apple.mpegurl or similar
                var contentType = headResponse.Content.Headers.ContentType?.MediaType ?? "";
                if (!IsHlsContentType(contentType) && !initialUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogDebug("[HlsProbeService] Content-Type '{ContentType}' doesn't look like HLS on {Host}",
                        contentType, HostOf(url));
                    return null;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("[HlsProbeService] HEAD request failed on {Host} ({ErrorType}), trying GET", HostOf(url), ex.GetType().Name);
            // Continue with GET request - some servers don't support HEAD
        }

        // Now fetch the actual content via validated redirects and bounded byte read
        var (content, effectiveUri) = await FetchBoundedPlaylistAsync(client, initialUri, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(content))
        {
            return null;
        }

        // Validate this is actually an HLS playlist
        if (!IsValidHlsPlaylist(content))
        {
            _logger.LogDebug("[HlsProbeService] Content does not appear to be a valid HLS playlist on {Host}", HostOf(url));
            return null;
        }

        // Check if this is a master playlist (contains variant streams)
        if (IsMasterPlaylist(content))
        {
            _logger.LogDebug("[HlsProbeService] Detected master playlist, fetching variant");
            var variantUri = ExtractFirstVariantUri(content, effectiveUri);

            if (variantUri == null || !OutboundHttpSecurity.TryValidateUri(variantUri, out var validatedVariant))
            {
                _logger.LogDebug("[HlsProbeService] No valid variant URL found in master playlist");
                return null;
            }

            // Fetch the variant playlist with validated redirects and bounded read
            var (variantContent, _) = await FetchBoundedPlaylistAsync(client, validatedVariant, cancellationToken).ConfigureAwait(false);
            content = variantContent;

            if (string.IsNullOrEmpty(content) || !IsValidHlsPlaylist(content))
            {
                return null;
            }
        }

        // Parse the media playlist for duration
        return ParseMediaPlaylistDuration(content);
    }

    private static async Task<(string? Content, Uri EffectiveUri)> FetchBoundedPlaylistAsync(
        HttpClient client,
        Uri uri,
        CancellationToken cancellationToken)
    {
        var (response, effectiveUri) = await OutboundHttpSecurity.SendWithValidatedRedirectsAsync(
            client,
            uri,
            (target, _) => new HttpRequestMessage(HttpMethod.Get, target),
            OutboundHttpSecurity.ManifestReadTimeout,
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                return (null, effectiveUri);
            }

            var text = await OutboundHttpSecurity.ReadBoundedStringAsync(
                response.Content,
                OutboundHttpSecurity.MaxManifestBytes,
                OutboundHttpSecurity.ManifestReadTimeout,
                cancellationToken).ConfigureAwait(false);
            return (text, effectiveUri);
        }
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "unknown-host";

    /// <summary>
    /// Check if the content type indicates an HLS playlist.
    /// </summary>
    private static bool IsHlsContentType(string contentType)
    {
        return contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
               contentType.Contains("x-mpegurl", StringComparison.OrdinalIgnoreCase) ||
               contentType.Contains("vnd.apple", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validate that the content is actually an HLS playlist.
    /// </summary>
    private static bool IsValidHlsPlaylist(string content)
    {
        // All HLS playlists must start with #EXTM3U
        if (!content.TrimStart().StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Should contain HLS-specific tags
        return content.Contains("#EXT-X-", StringComparison.OrdinalIgnoreCase) ||
               content.Contains("#EXTINF:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMasterPlaylist(string content)
    {
        // Master playlists contain #EXT-X-STREAM-INF tags
        return content.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase);
    }

    private static Uri? ExtractFirstVariantUri(string masterPlaylist, Uri baseUri)
    {
        var lines = masterPlaylist.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        for (int i = 0; i < lines.Length - 1; i++)
        {
            if (lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                var variantPath = lines[i + 1].Trim();

                if (string.IsNullOrEmpty(variantPath) || variantPath.StartsWith('#'))
                {
                    continue;
                }

                if (Uri.TryCreate(baseUri, variantPath, out var resolved))
                {
                    return resolved;
                }
            }
        }

        return null;
    }

    private double? ParseMediaPlaylistDuration(string content)
    {
        // Only calculate duration for VOD playlists (those with #EXT-X-ENDLIST)
        // Live streams don't have a complete duration
        if (!content.Contains("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("[HlsProbeService] Playlist does not have ENDLIST tag (live stream?), cannot determine duration");
            return null;
        }

        double totalDuration = 0;
        var matches = ExtInfRegex().Matches(content);

        foreach (Match match in matches)
        {
            if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var segmentDuration))
            {
                totalDuration += segmentDuration;
            }
        }

        if (totalDuration > 0)
        {
            return totalDuration;
        }

        _logger.LogDebug("[HlsProbeService] No EXTINF segments found in playlist");
        return null;
    }

    // Regex to match #EXTINF:duration, lines
    // Examples: #EXTINF:10.0, or #EXTINF:9.96667,title
    [GeneratedRegex(@"#EXTINF:(\d+\.?\d*)", RegexOptions.Compiled)]
    private static partial Regex ExtInfRegex();
}
