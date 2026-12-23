using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>Identifies one episode for an intro/credits lookup.</summary>
public sealed record SkipSegmentRequest(
    string? ImdbId, string? TmdbId, string? AniListId, string? MalId, int? Season, int Episode, long? RuntimeTicks,
    bool IsMovie = false);

/// <summary>A skippable part of an episode in ticks.</summary>
public sealed record SkipSegment(MediaSegmentType Type, long StartTicks, long EndTicks);

/// <summary>
/// Finds intro, recap and credits timestamps in community databases: AniSkip for anime,
/// then TheIntroDB (TMDB ids) and IntroDB (IMDb ids). None of them needs an API key.
/// </summary>
public class SkipSegmentService(
    IHttpClientFactory httpClientFactory, IMemoryCache cache, AniListClient? aniList, ILogger<SkipSegmentService> logger)
{
    public const string AniSkipUrl = "https://api.aniskip.com/v2/skip-times/";
    public const string TheIntroDbUrl = "https://api.theintrodb.org/v2/media";
    public const string IntroDbUrl = "https://api.introdb.app/segments";
    public const int MaxResponseBytes = 512 * 1024;

    // Credits that end this close to the end of the episode run to the end, which also lets clients show "Next episode".
    private static readonly long CreditsTailTicks = TimeSpan.FromSeconds(30).Ticks;
    private static readonly long PastEndTicks = TimeSpan.FromMinutes(10).Ticks;
    private static readonly TimeSpan HitCacheTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan EmptyCacheTtl = TimeSpan.FromHours(2);
    private static readonly TimeSpan TransientFailureCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MalIdHitCacheTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan MalIdMissCacheTtl = TimeSpan.FromHours(2);

    private readonly ConcurrentDictionary<string, InFlightLookup> _inFlight = new(StringComparer.Ordinal);

    internal TimeSpan SourceTimeout { get; init; } = TimeSpan.FromSeconds(6);

    internal TimeSpan TransientNegativeTtl { get; init; } = TransientFailureCacheTtl;

    internal sealed record WarmResult(IReadOnlyList<SkipSegment> Segments, bool FromCache, bool RateLimited);

    private sealed class InFlightLookup
    {
        private int _waiters;
        private readonly Lazy<Task<LookupResult>> _task;

        public InFlightLookup(Func<InFlightLookup, Task<LookupResult>> start)
        {
            Cts = new CancellationTokenSource();
            _task = new Lazy<Task<LookupResult>>(() => start(this), LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public CancellationTokenSource Cts { get; }

        public Task<LookupResult> Task => _task.Value;

        public bool TryAddWaiter()
        {
            while (true)
            {
                int current = Volatile.Read(ref _waiters);
                if (current < 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _waiters, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public bool ReleaseWaiter(bool cancelIfLast)
        {
            while (true)
            {
                int current = Volatile.Read(ref _waiters);
                if (current <= 0)
                {
                    return false;
                }

                int next = current == 1 && cancelIfLast ? -1 : current - 1;
                if (Interlocked.CompareExchange(ref _waiters, next, current) == current)
                {
                    return next == -1;
                }
            }
        }
    }

    private sealed record CachedMalId(int? MalId);

    private sealed record ProviderResult(RawSegments Segments, bool TransientFailure, bool RateLimited = false);

    private sealed record LookupResult(RawSegments Segments, bool HadTransientFailure, bool RateLimited);

    public static SkipSegmentRequest? BuildRequest(Episode episode, Series? series)
    {
        if (episode.IndexNumber is not { } number || series == null)
        {
            return null;
        }

        string? Id(string name) => series.GetProviderId(name) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

        var request = new SkipSegmentRequest(
            Id("Imdb"), Id("Tmdb"), Id("AniList"), Id("Mal") ?? Id("MyAnimeList"),
            episode.ParentIndexNumber, number, episode.RunTimeTicks);
        return HasEligibleProvider(request) ? request : null;
    }

    /// <summary>Builds a movie lookup; only TheIntroDB (TMDB ids) carries movie markers.</summary>
    public static SkipSegmentRequest? BuildRequest(Movie movie)
    {
        string? Id(string name) => movie.GetProviderId(name) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

        var request = new SkipSegmentRequest(Id("Imdb"), Id("Tmdb"), null, null, null, 0, movie.RunTimeTicks, IsMovie: true);
        return HasEligibleProvider(request) ? request : null;
    }

    /// <summary>Builds a lookup for any supported item (episode or movie), resolving the parent series when needed.</summary>
    public static SkipSegmentRequest? BuildRequest(BaseItem? item, ILibraryManager? libraryManager)
    {
        switch (item)
        {
            case Episode episode:
                var series = (episode.SeriesId != Guid.Empty ? libraryManager?.GetItemById(episode.SeriesId) as Series : null)
                    ?? episode.Series;
                return BuildRequest(episode, series);
            case Movie movie:
                return BuildRequest(movie);
            default:
                return null;
        }
    }

    public static bool HasEligibleProvider(SkipSegmentRequest request)
    {
        if (request.IsMovie)
        {
            return !string.IsNullOrWhiteSpace(request.TmdbId);
        }

        bool hasMalOrAniList = !string.IsNullOrWhiteSpace(request.MalId) || !string.IsNullOrWhiteSpace(request.AniListId);
        bool hasImdbOrTmdb = !string.IsNullOrWhiteSpace(request.ImdbId) || !string.IsNullOrWhiteSpace(request.TmdbId);
        return (request.Season is null or <= 1 && hasMalOrAniList) ||
            (request.Season != null && hasImdbOrTmdb);
    }

    private static string CacheKey(SkipSegmentRequest request) =>
        request.IsMovie
            ? $"mediarow-skip:movie:{request.TmdbId}"
            : $"mediarow-skip:{request.ImdbId}:{request.TmdbId}:{request.AniListId}:{request.MalId}:{request.Season}:{request.Episode}";

    internal bool IsCached(SkipSegmentRequest request) =>
        cache.TryGetValue<RawSegments>(CacheKey(request), out var cached) && cached != null;

    public async Task<IReadOnlyList<SkipSegment>> GetSegmentsAsync(SkipSegmentRequest request, CancellationToken cancellationToken)
    {
        var result = await GetOrWarmAsync(request, cancellationToken).ConfigureAwait(false);
        return result.Segments;
    }

    internal Task<WarmResult> WarmSegmentsAsync(SkipSegmentRequest request, CancellationToken cancellationToken) =>
        GetOrWarmAsync(request, cancellationToken);

    private async Task<WarmResult> GetOrWarmAsync(SkipSegmentRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = CacheKey(request);
        if (cache.TryGetValue<RawSegments>(key, out var cached) && cached != null)
        {
            return new WarmResult(Normalize(cached, request.RuntimeTicks), FromCache: true, RateLimited: false);
        }

        var outcome = await CoalesceLookupAsync(key, request, cancellationToken).ConfigureAwait(false);
        return new WarmResult(Normalize(outcome.Segments, request.RuntimeTicks), FromCache: false, outcome.RateLimited);
    }

    private async Task<LookupResult> CoalesceLookupAsync(string key, SkipSegmentRequest request, CancellationToken cancellationToken)
    {
        InFlightLookup entry;
        while (true)
        {
            var candidate = new InFlightLookup(e => RunAndCacheAsync(key, request, e));
            entry = _inFlight.GetOrAdd(key, candidate);
            if (entry.TryAddWaiter())
            {
                break;
            }

            _inFlight.TryRemove(new KeyValuePair<string, InFlightLookup>(key, entry));
        }

        bool cancelledByCaller = false;
        try
        {
            return await entry.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelledByCaller = true;
            throw;
        }
        finally
        {
            if (entry.ReleaseWaiter(cancelIfLast: cancelledByCaller))
            {
                _inFlight.TryRemove(new KeyValuePair<string, InFlightLookup>(key, entry));
                entry.Cts.Cancel();
            }
        }
    }

    private async Task<LookupResult> RunAndCacheAsync(string key, SkipSegmentRequest request, InFlightLookup entry)
    {
        try
        {
            var outcome = await LookupAsync(request, entry.Cts.Token).ConfigureAwait(false);
            if (!entry.Cts.IsCancellationRequested)
            {
                var ttl = !outcome.Segments.IsEmpty
                    ? HitCacheTtl
                    : outcome.HadTransientFailure ? TransientNegativeTtl : EmptyCacheTtl;
                cache.Set(key, outcome.Segments, ttl);
            }

            return outcome;
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, InFlightLookup>(key, entry));
        }
    }

    internal static IReadOnlyList<SkipSegment> Normalize(RawSegments raw, long? runtimeTicks)
    {
        var result = new List<SkipSegment>();
        void Add(MediaSegmentType type, (long Start, long? End)? range)
        {
            if (range is not { } value || value.Start < 0 || (runtimeTicks is { } limit && value.Start >= limit))
            {
                return;
            }

            long end;
            if (type == MediaSegmentType.Preview && value.End is null)
            {
                // A preview without an end runs to the end of the file.
                if (runtimeTicks is not { } previewEnd)
                {
                    return;
                }

                end = previewEnd;
            }
            else if (type == MediaSegmentType.Outro &&
                (value.End is null || (runtimeTicks is { } runtime && value.End >= runtime - CreditsTailTicks)))
            {
                end = Math.Max(runtimeTicks ?? 0, value.End ?? value.Start) + PastEndTicks;
            }
            else if (value.End is { } given)
            {
                end = runtimeTicks is { } length ? Math.Min(given, length) : given;
            }
            else
            {
                return;
            }

            if (end > value.Start)
            {
                result.Add(new SkipSegment(type, value.Start, end));
            }
        }

        Add(MediaSegmentType.Recap, raw.Recap);
        Add(MediaSegmentType.Intro, raw.Intro);
        Add(MediaSegmentType.Outro, raw.Outro);
        Add(MediaSegmentType.Preview, raw.Preview);
        return result.OrderBy(segment => segment.StartTicks).ToList();
    }

    private async Task<LookupResult> LookupAsync(SkipSegmentRequest request, CancellationToken cancellationToken)
    {
        var sources = new List<Task<ProviderResult>>();
        if (request.IsMovie)
        {
            if (!string.IsNullOrWhiteSpace(request.TmdbId))
            {
                var movieUrl = $"{TheIntroDbUrl}?tmdb_id={Uri.EscapeDataString(request.TmdbId)}";
                sources.Add(Safe("TheIntroDB", () => FromTheIntroDbAsync(movieUrl, cancellationToken), cancellationToken));
            }
        }
        else if (request.Season is null or <= 1 && (request.MalId != null || request.AniListId != null))
        {
            sources.Add(Safe("AniSkip", () => FromAniSkipAsync(request, cancellationToken), cancellationToken));
        }

        if (!request.IsMovie && !string.IsNullOrWhiteSpace(request.TmdbId) && request.Season != null)
        {
            var url = $"{TheIntroDbUrl}?tmdb_id={Uri.EscapeDataString(request.TmdbId)}&season={request.Season}&episode={request.Episode}";
            sources.Add(Safe("TheIntroDB", () => FromTheIntroDbAsync(url, cancellationToken), cancellationToken));
        }

        if (!request.IsMovie && !string.IsNullOrWhiteSpace(request.ImdbId) && request.Season != null)
        {
            var url = $"{IntroDbUrl}?imdb_id={Uri.EscapeDataString(request.ImdbId)}&season={request.Season}&episode={request.Episode}";
            sources.Add(Safe("IntroDB", () => FromIntroDbAsync(url, cancellationToken), cancellationToken));
        }

        var found = await Task.WhenAll(sources).ConfigureAwait(false);
        var merged = new RawSegments(
            found.Select(source => source.Segments.Intro).FirstOrDefault(range => range != null),
            found.Select(source => source.Segments.Recap).FirstOrDefault(range => range != null),
            found.Select(source => source.Segments.Outro).FirstOrDefault(range => range != null),
            found.Select(source => source.Segments.Preview).FirstOrDefault(range => range != null));
        return new LookupResult(
            merged,
            found.Any(source => source.TransientFailure),
            found.Any(source => source.RateLimited));
    }

    private async Task<ProviderResult> Safe(string source, Func<Task<RawSegments>> lookup, CancellationToken cancellationToken)
    {
        try
        {
            return new ProviderResult(await lookup().ConfigureAwait(false), TransientFailure: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogDebug("[Mediarow] {Source} skip lookup failed ({ErrorType}, status={Status})", source, ex.GetType().Name, ex.StatusCode);
            return new ProviderResult(RawSegments.Empty, TransientFailure: true, RateLimited: ex.StatusCode == HttpStatusCode.TooManyRequests);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogDebug("[Mediarow] {Source} skip lookup failed ({ErrorType})", source, ex.GetType().Name);
            return new ProviderResult(RawSegments.Empty, TransientFailure: true);
        }
    }

    private async Task<RawSegments> FromAniSkipAsync(SkipSegmentRequest request, CancellationToken cancellationToken)
    {
        var malId = request.MalId;
        if (string.IsNullOrWhiteSpace(malId) && aniList != null &&
            int.TryParse(request.AniListId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var anilistId))
        {
            var malCacheKey = $"mediarow-skip:anilist-mal:{anilistId}";
            if (cache.TryGetValue<CachedMalId>(malCacheKey, out var cachedMal) && cachedMal != null)
            {
                malId = cachedMal.MalId?.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                using var malTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                malTimeout.CancelAfter(SourceTimeout);
                int? mal;
                try
                {
                    mal = await aniList.GetMalIdAsync(anilistId, malTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && malTimeout.IsCancellationRequested)
                {
                    throw new HttpRequestException("AniList MAL ID lookup timed out.", null, HttpStatusCode.GatewayTimeout);
                }

                cache.Set(malCacheKey, new CachedMalId(mal), mal.HasValue ? MalIdHitCacheTtl : MalIdMissCacheTtl);
                malId = mal?.ToString(CultureInfo.InvariantCulture);
            }
        }

        if (string.IsNullOrWhiteSpace(malId))
        {
            return RawSegments.Empty;
        }

        var url = $"{AniSkipUrl}{Uri.EscapeDataString(malId)}/{request.Episode}?types=op&types=ed&types=recap&episodeLength=0";
        using var json = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
        if (json == null || !json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return RawSegments.Empty;
        }

        // Several releases may be submitted; take the one whose length is closest to ours.
        var runtimeSeconds = request.RuntimeTicks / (double)TimeSpan.TicksPerSecond;
        (long, long?)? Pick(string type) => results.EnumerateArray()
            .Where(result => result.TryGetProperty("skipType", out var skip) && skip.GetString() == type &&
                result.TryGetProperty("interval", out _))
            .OrderBy(result => runtimeSeconds is { } length && result.TryGetProperty("episodeLength", out var episodeLength) && episodeLength.ValueKind == JsonValueKind.Number &&
                episodeLength.TryGetDouble(out var seconds) ? Math.Abs(seconds - length) : 0)
            .Select(result =>
            {
                var interval = result.GetProperty("interval");
                return ((long, long?)?)(Seconds(interval, "startTime") ?? 0, Seconds(interval, "endTime"));
            })
            .FirstOrDefault();

        return new RawSegments(Pick("op"), Pick("recap"), Pick("ed"));
    }

    private async Task<RawSegments> FromTheIntroDbAsync(string url, CancellationToken cancellationToken)
    {
        using var json = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
        if (json == null)
        {
            return RawSegments.Empty;
        }

        return new RawSegments(
            Range(json.RootElement, "intro"), Range(json.RootElement, "recap"), Range(json.RootElement, "credits"),
            Range(json.RootElement, "preview"));
    }

    private async Task<RawSegments> FromIntroDbAsync(string url, CancellationToken cancellationToken)
    {
        using var json = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
        if (json == null)
        {
            return RawSegments.Empty;
        }

        return new RawSegments(
            Range(json.RootElement, "intro"), Range(json.RootElement, "recap"),
            Range(json.RootElement, "outro") ?? Range(json.RootElement, "credits"),
            Range(json.RootElement, "preview"));
    }

    // Accepts {"start_ms":..,"end_ms":..} or an array of them.
    private static (long Start, long? End)? Range(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            value = value.EnumerateArray().FirstOrDefault(entry => entry.ValueKind == JsonValueKind.Object);
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var start = Milliseconds(value, "start_ms") ?? Seconds(value, "start_sec");
        var end = Milliseconds(value, "end_ms") ?? Seconds(value, "end_sec");
        return start == null && end == null ? null : (start ?? 0, end);
    }

    private static long? Milliseconds(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var ms)
            ? (long)(ms * TimeSpan.TicksPerMillisecond)
            : null;

    private static long? Seconds(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var seconds)
            ? (long)(seconds * TimeSpan.TicksPerSecond)
            : null;

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        if (!OutboundHttpSecurity.TryValidateUri(url, out var initialUri))
        {
            throw new HttpRequestException("Skip segment lookup targeted an invalid or blocked URL.");
        }

        using var client = httpClientFactory.CreateClient(OutboundHttpSecurity.ProbeClientName);
        var (response, _) = await OutboundHttpSecurity.SendWithValidatedRedirectsAsync(
            client,
            initialUri,
            (uri, _) =>
            {
                var message = new HttpRequestMessage(HttpMethod.Get, uri);
                message.Headers.UserAgent.ParseAdd("Jellyfin-Mediarow");
                message.Headers.Accept.ParseAdd("application/json");
                return message;
            },
            SourceTimeout,
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            {
                throw new HttpRequestException($"Skip segment provider returned {(int)response.StatusCode}.", null, response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var payload = await OutboundHttpSecurity.ReadBoundedBytesAsync(
                response.Content,
                MaxResponseBytes,
                SourceTimeout,
                cancellationToken).ConfigureAwait(false);
            return JsonDocument.Parse(payload);
        }
    }

    internal sealed record RawSegments(
        (long Start, long? End)? Intro,
        (long Start, long? End)? Recap,
        (long Start, long? End)? Outro,
        (long Start, long? End)? Preview = null)
    {
        public static readonly RawSegments Empty = new(null, null, null);

        public bool IsEmpty => Intro == null && Recap == null && Outro == null && Preview == null;
    }
}
