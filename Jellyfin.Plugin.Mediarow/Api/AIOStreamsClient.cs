using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Api;

/// <summary>Client for the configured AIOStreams Stremio addon.</summary>
public class AIOStreamsClient : IAIOStreamsClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AIOStreamsClient> _logger;
    private readonly ConcurrentDictionary<string, Lazy<Task<AIOStreamsResponse>>> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AddonHealth> _health = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _lookupSlots = new(8, 8);
    private AddonEndpoint? _endpoint;
    private static readonly Regex ImdbIdPattern = new(@"^tt[0-9]+$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Consecutive failed lookups after which the addon is given a cooldown instead of more requests.</summary>
    public const int FailuresBeforeCooldown = 3;

    /// <summary>Maximum allowed upstream AIOStreams JSON response size (4 MiB).</summary>
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    private static readonly TimeSpan MaxCooldown = TimeSpan.FromSeconds(60);

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public AIOStreamsClient(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<AIOStreamsClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    protected virtual PluginConfiguration Config => MediarowPlugin.Instance?.Configuration ?? new PluginConfiguration();

    public bool IsConfigured => GetEndpoint(Config.AIOStreamsUrl) != null;

    public static bool TryGetBaseUrl(string? configuredUrl, out string baseUrl)
    {
        baseUrl = (configuredUrl ?? string.Empty).Trim().TrimEnd('/');
        if (baseUrl.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase))
        {
            baseUrl = baseUrl[..^"/manifest.json".Length];
        }

        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo) &&
            string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
    }

    public Task<AIOStreamsResponse?> GetMovieStreamsAsync(string imdbId, CancellationToken cancellationToken = default)
    {
        ValidateImdbId(imdbId);
        return GetResponseCopyAsync("movie", imdbId, cancellationToken);
    }

    public Task<AIOStreamsResponse?> GetEpisodeStreamsAsync(string imdbId, int season, int episode, CancellationToken cancellationToken = default)
    {
        ValidateImdbId(imdbId);
        ArgumentOutOfRangeException.ThrowIfNegative(season);
        ArgumentOutOfRangeException.ThrowIfLessThan(episode, 1);
        return GetResponseCopyAsync("series", $"{imdbId}:{season}:{episode}", cancellationToken);
    }

    private async Task<AIOStreamsResponse?> GetResponseCopyAsync(string type, string id, CancellationToken cancellationToken)
        => (await GetStreamsAsync(type, id, cancellationToken).ConfigureAwait(false)).Copy();

    // Only StreamResolverService consumes these shared snapshots. It reads them and creates independent candidates.
    internal Task<AIOStreamsResponse> GetResolutionResponseAsync(string imdbId, int? season, int? episode, CancellationToken cancellationToken)
    {
        ValidateImdbId(imdbId);
        return season.HasValue && episode.HasValue
            ? GetStreamsAsync("series", $"{imdbId}:{season.Value}:{episode.Value}", cancellationToken)
            : GetStreamsAsync("movie", imdbId, cancellationToken);
    }

    internal AIOStreamsResponse? GetCachedResolutionResponse(string imdbId, int? season, int? episode)
    {
        var endpoint = GetEndpoint(Config.AIOStreamsUrl);
        if (endpoint == null)
        {
            return null;
        }

        var (type, id) = season.HasValue && episode.HasValue
            ? ("series", $"{imdbId}:{season.Value}:{episode.Value}")
            : ("movie", imdbId);
        return _cache.Get<AIOStreamsResponse>(StreamCacheKey(endpoint.Identity, type, id));
    }

    private Task<AIOStreamsResponse> GetStreamsAsync(string type, string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = Config;
        var endpoint = GetEndpoint(config.AIOStreamsUrl);
        if (endpoint == null)
        {
            _logger.LogWarning("[Mediarow] AIOStreams requires a valid HTTP(S) addon URL without a query or fragment");
            throw new InvalidOperationException("Configure a valid AIOStreams addon URL before playback.");
        }

        var cacheKey = StreamCacheKey(endpoint.Identity, type, id);
        if (_cache.TryGetValue<AIOStreamsResponse>(cacheKey, out var cached) && cached != null)
        {
            return Task.FromResult(cached);
        }

        // Callers asking for the same title at once (an early prefetch, the details page, PlaybackInfo) share one
        // request; it runs without their cancellation so one closed page does not abort the others.
        Lazy<Task<AIOStreamsResponse>>? created = null;
        created = new Lazy<Task<AIOStreamsResponse>>(
            () => FetchAndCacheAsync(endpoint, type, id, cacheKey, config.AioStreamsLookupTimeoutMs, created!),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var fetch = _inFlight.GetOrAdd(cacheKey, created);
        return fetch.Value.WaitAsync(cancellationToken);
    }

    public void InvalidateStreams(string imdbId, int? season = null, int? episode = null)
    {
        ValidateImdbId(imdbId);
        var endpoint = GetEndpoint(Config.AIOStreamsUrl);
        if (endpoint == null)
        {
            return;
        }

        var (type, id) = season.HasValue && episode.HasValue
            ? ("series", $"{imdbId}:{season.Value}:{episode.Value}")
            : ("movie", imdbId);
        var cacheKey = StreamCacheKey(endpoint.Identity, type, id);
        _cache.Remove(cacheKey);
        _inFlight.TryRemove(cacheKey, out _);
    }

    /// <summary>
    /// Remaining cooldown of the configured addon after repeated failures, or <see cref="TimeSpan.Zero"/>.
    /// </summary>
    public TimeSpan GetCooldownRemaining()
    {
        var endpoint = GetEndpoint(Config.AIOStreamsUrl);
        if (endpoint == null || !_health.TryGetValue(endpoint.Identity, out var health))
        {
            return TimeSpan.Zero;
        }

        var remaining = health.CooldownUntil - Clock.GetUtcNow();
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// Wait before the single retry of a transient failure. Exponential with jitter; honours a short Retry-After.
    /// </summary>
    protected virtual TimeSpan GetRetryDelay(TimeSpan? retryAfter)
    {
        if (retryAfter is { } requested && requested > TimeSpan.Zero)
        {
            return requested < TimeSpan.FromSeconds(5) ? requested : TimeSpan.FromSeconds(5);
        }

        return TimeSpan.FromMilliseconds(500 + Random.Shared.Next(0, 250));
    }

    private static string AddonIdentity(string baseUrl) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(baseUrl)));

    private AddonEndpoint? GetEndpoint(string? configuredUrl)
    {
        var endpoint = Volatile.Read(ref _endpoint);
        if (endpoint != null && string.Equals(endpoint.ConfiguredUrl, configuredUrl, StringComparison.Ordinal))
        {
            return endpoint;
        }

        if (!TryGetBaseUrl(configuredUrl, out var baseUrl))
        {
            return null;
        }

        endpoint = new AddonEndpoint(configuredUrl!, baseUrl, AddonIdentity(baseUrl));
        Volatile.Write(ref _endpoint, endpoint);
        return endpoint;
    }

    private sealed record AddonEndpoint(string ConfiguredUrl, string BaseUrl, string Identity);

    private static string StreamCacheKey(string addonIdentity, string type, string id) => $"aiostreams:{addonIdentity}:{type}:{id}";

    private async Task<AIOStreamsResponse> FetchAndCacheAsync(
        AddonEndpoint endpoint,
        string type,
        string id,
        string cacheKey,
        int timeoutMs,
        Lazy<Task<AIOStreamsResponse>> entry)
    {
        AddonHealth? health = null;
        var isHalfOpenProbe = false;
        try
        {
            // A preceding shared fetch can finish between our initial cache check and installing this entry.
            if (_cache.TryGetValue<AIOStreamsResponse>(cacheKey, out var cached) && cached != null)
            {
                return cached;
            }

            health = _health.GetOrAdd(endpoint.Identity, static _ => new AddonHealth());
            var now = Clock.GetUtcNow();
            if (!health.TryAcquireRequest(now, out var cooldown, out isHalfOpenProbe))
            {
                // During a failure cascade or while a single half-open probe is running, fail fast.
                var waitSeconds = Math.Max(1, (int)Math.Ceiling(cooldown.TotalSeconds));
                _logger.LogDebug("[Mediarow] AIOStreams cooling down for {Seconds}s; skipping {Type} {Id}", waitSeconds, type, id);
                throw new HttpRequestException(
                    $"AIOStreams is temporarily paused after repeated failures. Retrying in {waitSeconds} seconds.",
                    null, HttpStatusCode.ServiceUnavailable);
            }

            try
            {
                var data = await FetchWithBudgetAsync(endpoint.BaseUrl, type, id, cacheKey, Math.Clamp(timeoutMs, 100, 30000), entry).ConfigureAwait(false);
                health.RecordSuccess();
                isHalfOpenProbe = false;
                return data;
            }
            catch (HttpRequestException ex)
            {
                if (IsTransient(ex))
                {
                    var failures = health.RecordFailure(Clock.GetUtcNow(), MaxCooldown);
                    isHalfOpenProbe = false;
                    if (failures >= FailuresBeforeCooldown)
                    {
                        _logger.LogWarning("[Mediarow] AIOStreams failed {Count} times in a row; pausing lookups briefly", failures);
                    }
                }
                else if (isHalfOpenProbe)
                {
                    // A non-transient HTTP 400/404 response proves the addon is reachable again.
                    health.RecordSuccess();
                    isHalfOpenProbe = false;
                }

                throw;
            }
        }
        finally
        {
            if (isHalfOpenProbe && health != null)
            {
                health.ReleaseProbe();
            }

            _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<AIOStreamsResponse>>>(cacheKey, entry));
        }
    }

    private async Task<AIOStreamsResponse> FetchWithBudgetAsync(
        string baseUrl,
        string type,
        string id,
        string cacheKey,
        int timeoutMs,
        Lazy<Task<AIOStreamsResponse>> entry)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        var started = Stopwatch.GetTimestamp();
        try
        {
            await _lookupSlots.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw LookupTimeout(type, id, timeoutMs, started);
        }

        try
        {
            return await FetchAsync(baseUrl, type, id, cacheKey, timeoutMs, started, entry, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            _lookupSlots.Release();
        }
    }

    private async Task<AIOStreamsResponse> FetchAsync(
        string baseUrl,
        string type,
        string id,
        string cacheKey,
        int timeoutMs,
        long started,
        Lazy<Task<AIOStreamsResponse>> entry,
        CancellationToken deadline)
    {
        using var client = _httpClientFactory.CreateClient(nameof(AIOStreamsClient));
        client.Timeout = Timeout.InfiniteTimeSpan;
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/stream/{type}/{id}.json");
            request.Headers.UserAgent.ParseAdd("Mediarow/2.0.0");
            request.Headers.Accept.ParseAdd("application/json");
            TimeSpan? retryAfter = null;
            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    retryAfter = response.Headers.RetryAfter?.Delta
                        ?? (response.Headers.RetryAfter?.Date is DateTimeOffset date ? date - Clock.GetUtcNow() : null);
                    _logger.LogWarning("[Mediarow] AIOStreams returned HTTP {Status} for {Type} {Id}", (int)response.StatusCode, type, id);
                    throw new HttpRequestException($"AIOStreams returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
                }

                var remaining = TimeSpan.FromMilliseconds(timeoutMs) - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    throw LookupTimeout(type, id, timeoutMs, started);
                }

                var payload = await OutboundHttpSecurity.ReadBoundedBytesAsync(
                    response.Content,
                    MaxResponseBytes,
                    remaining,
                    deadline).ConfigureAwait(false);
                var result = JsonSerializer.Deserialize<AIOStreamsResponse>(payload, JsonOptions);
                if (result?.Streams == null)
                {
                    throw new JsonException("AIOStreams did not return a streams array.");
                }

                // Do not clobber the cache if this request was superseded by InvalidateStreams while in flight.
                if (_inFlight.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, entry))
                {
                    // Addon ordering and notWebReady hints are not codec evidence: Jellyfin probes the selected file.
                    _cache.Set(cacheKey, result, result.Streams.Count == 0 ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(5));
                }

                _logger.LogDebug("[Mediarow] AIOStreams upstream {Type} {Id} completed in {Elapsed:F2} ms with {Count} streams",
                    type, id, Stopwatch.GetElapsedTime(started).TotalMilliseconds, result.Streams.Count);
                return result;
            }
            catch (Exception ex) when (attempt == 0 && !deadline.IsCancellationRequested && IsTransient(ex))
            {
                var delay = GetRetryDelay(retryAfter);
                if (delay >= TimeSpan.FromMilliseconds(timeoutMs) - Stopwatch.GetElapsedTime(started))
                {
                    throw RequestFailure(type, id, ex, started);
                }

                _logger.LogDebug("[Mediarow] Retrying AIOStreams {Type} {Id} once after {ErrorType}", type, id, ex.GetType().Name);
                try
                {
                    await Task.Delay(delay, deadline).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    throw LookupTimeout(type, id, timeoutMs, started);
                }
            }
            catch (Exception ex) when (deadline.IsCancellationRequested && ex is OperationCanceledException or HttpRequestException)
            {
                throw LookupTimeout(type, id, timeoutMs, started);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
            {
                throw RequestFailure(type, id, ex, started);
            }
        }
    }

    private HttpRequestException LookupTimeout(string type, string id, int budgetMs, long started)
    {
        _logger.LogWarning("[Mediarow] AIOStreams upstream {Type} {Id} timed out in {Elapsed:F2} ms (budget {Budget} ms)",
            type, id, Stopwatch.GetElapsedTime(started).TotalMilliseconds, budgetMs);
        return new HttpRequestException("AIOStreams did not respond within the configured lookup timeout.", null, HttpStatusCode.GatewayTimeout);
    }

    private HttpRequestException RequestFailure(string type, string id, Exception exception, long started)
    {
        // HTTP exception messages may contain the private addon URL.
        _logger.LogWarning("[Mediarow] AIOStreams upstream {Type} {Id} failed in {Elapsed:F2} ms ({ErrorType})",
            type, id, Stopwatch.GetElapsedTime(started).TotalMilliseconds, exception.GetType().Name);
        return new HttpRequestException("AIOStreams could not return streams. Check the addon configuration and server connectivity.",
            null, (exception as HttpRequestException)?.StatusCode);
    }

    /// <summary>
    /// Timeouts, connection failures, 403 (CDN/WAF challenges), 408, 429 and 5xx are retried once; other errors are final.
    /// </summary>
    public static bool IsTransient(Exception exception) => exception switch
    {
        OperationCanceledException => true,
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: { } status } => IsTransientStatus((int)status),
        _ => false
    };

    public static bool IsTransientStatus(int status) => status is 403 or 408 or 429 or >= 500;

    private sealed class AddonHealth
    {
        private readonly object _lock = new();
        private int _failures;
        private DateTimeOffset _cooldownUntil;
        private bool _probeInFlight;

        public DateTimeOffset CooldownUntil
        {
            get { lock (_lock) return _cooldownUntil; }
        }

        public bool TryAcquireRequest(DateTimeOffset now, out TimeSpan remainingCooldown, out bool isHalfOpenProbe)
        {
            lock (_lock)
            {
                if (_cooldownUntil > now)
                {
                    remainingCooldown = _cooldownUntil - now;
                    isHalfOpenProbe = false;
                    return false;
                }

                if (_failures >= FailuresBeforeCooldown)
                {
                    if (_probeInFlight)
                    {
                        remainingCooldown = TimeSpan.FromSeconds(1);
                        isHalfOpenProbe = false;
                        return false;
                    }

                    _probeInFlight = true;
                    remainingCooldown = TimeSpan.Zero;
                    isHalfOpenProbe = true;
                    return true;
                }

                remainingCooldown = TimeSpan.Zero;
                isHalfOpenProbe = false;
                return true;
            }
        }

        public void RecordSuccess()
        {
            lock (_lock)
            {
                _failures = 0;
                _cooldownUntil = default;
                _probeInFlight = false;
            }
        }

        public void ReleaseProbe()
        {
            lock (_lock)
            {
                _probeInFlight = false;
            }
        }

        public int RecordFailure(DateTimeOffset now, TimeSpan maxCooldown)
        {
            lock (_lock)
            {
                _probeInFlight = false;
                _failures++;
                if (_failures >= FailuresBeforeCooldown)
                {
                    var seconds = Math.Min(maxCooldown.TotalSeconds, 5 * Math.Pow(2, _failures - FailuresBeforeCooldown));
                    _cooldownUntil = now.AddSeconds(seconds);
                }

                return _failures;
            }
        }
    }

    private static void ValidateImdbId(string imdbId)
    {
        if (string.IsNullOrWhiteSpace(imdbId) || !ImdbIdPattern.IsMatch(imdbId))
        {
            throw new ArgumentException("A valid IMDb ID beginning with tt is required.", nameof(imdbId));
        }
    }
}
