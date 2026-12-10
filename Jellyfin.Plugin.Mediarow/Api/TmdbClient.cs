using System.Net.Http.Json;
using Jellyfin.Plugin.Mediarow.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Api;

public class TmdbClient : ITmdbClient
{
    private const string BaseUrl = "https://api.themoviedb.org/3";
    private const string DefaultImageBaseUrl = "https://image.tmdb.org/t/p/";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<TmdbClient> _logger;

    private string? _imageBaseUrl;
    private readonly SemaphoreSlim _configLock = new(1, 1);

    // Cache key prefixes
    private const string SearchCachePrefix = "tmdb:search:";
    private const string MovieCachePrefix = "tmdb:movie:";
    private const string SeriesExternalCachePrefix = "tmdb:series_ext:";
    private const int MaxConcurrentSeasonFetches = 6;

    public TmdbClient(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<TmdbClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    private TimeSpan CacheDuration => TimeSpan.FromMinutes(
        MediarowPlugin.Instance?.Configuration.CacheTtlMinutes ?? 60);

    public bool IsConfigured => !string.IsNullOrEmpty(GetApiKey());

    private string GetApiKey()
    {
        return MediarowPlugin.Instance?.Configuration.TmdbApiKey ?? string.Empty;
    }

    private HttpClient CreateClient()
    {
        return _httpClientFactory.CreateClient();
    }

    private string AppendApiKey(string url)
    {
        var apiKey = Uri.EscapeDataString(GetApiKey().Trim());
        var separator = url.Contains('?') ? '&' : '?';
        return $"{url}{separator}api_key={apiKey}";
    }

    /// <summary>
    /// Get the language code for TMDB API requests.
    /// Returns null if LanguageMode is Default (will use TMDB's default behavior).
    /// </summary>
    private string? GetLanguageCode()
    {
        return MediarowPlugin.Instance?.Configuration.GetTmdbLanguageCode();
    }

    public async Task<IReadOnlyList<TmdbMovieResult>> SearchMoviesAsync(string query, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            _logger.LogDebug("TMDB client not configured, skipping search");
            return Array.Empty<TmdbMovieResult>();
        }

        // Check cache first (case-insensitive)
        var language = GetLanguageCode();
        var cacheKey = $"{SearchCachePrefix}{query.ToLowerInvariant()}:{language ?? "default"}";
        if (_cache.TryGetValue<IReadOnlyList<TmdbMovieResult>>(cacheKey, out var cachedResults) && cachedResults != null)
        {
            _logger.LogDebug("TMDB search cache hit for: {Query} ({Count} results)", query, cachedResults.Count);
            return cachedResults;
        }

        try
        {
            var client = CreateClient();
            var encodedQuery = Uri.EscapeDataString(query);
            var languageParam = !string.IsNullOrEmpty(language) ? $"&language={language}" : "";
            var url = AppendApiKey($"{BaseUrl}/search/movie?query={encodedQuery}&include_adult=false{languageParam}");

            _logger.LogDebug("Searching TMDB for: {Query} (language: {Language})", query, language ?? "default");

            var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("TMDB search failed: {StatusCode}", response.StatusCode);
                return Array.Empty<TmdbMovieResult>();
            }

            var searchResponse = await response.Content.ReadFromJsonAsync<TmdbSearchResponse>(cancellationToken);
            var results = searchResponse?.Results ?? new List<TmdbMovieResult>();

            // Cache the results
            _cache.Set(cacheKey, (IReadOnlyList<TmdbMovieResult>)results, CacheDuration);
            _logger.LogDebug("TMDB search returned {Count} results (cached)", results.Count);

            return results;
        }
        catch (Exception ex)
        {
            _logger.LogError("Error searching TMDB for: {Query} ({ErrorType})", query, ex.GetType().Name);
            return Array.Empty<TmdbMovieResult>();
        }
    }

    public async Task<TmdbMovieDetails?> GetMovieDetailsAsync(int movieId, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            _logger.LogDebug("TMDB client not configured, skipping movie lookup");
            return null;
        }

        // Check cache first
        var language = GetLanguageCode();
        var cacheKey = $"{MovieCachePrefix}{movieId}:{language ?? "default"}";
        if (_cache.TryGetValue<TmdbMovieDetails>(cacheKey, out var cachedMovie) && cachedMovie != null)
        {
            _logger.LogDebug("TMDB movie cache hit for: {MovieId}", movieId);
            return cachedMovie;
        }

        try
        {
            var client = CreateClient();
            var languageParam = !string.IsNullOrEmpty(language) ? $"&language={language}" : "";
            // Use append_to_response to get credits, release dates, keywords, and images in the same request
            var url = AppendApiKey($"{BaseUrl}/movie/{movieId}?append_to_response=credits,release_dates,keywords,images&include_image_language=en,null{languageParam}");

            _logger.LogDebug("Fetching TMDB movie with credits: {MovieId} (language: {Language})", movieId, language ?? "default");

            var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("TMDB movie lookup failed: {StatusCode}", response.StatusCode);
                return null;
            }

            var movie = await response.Content.ReadFromJsonAsync<TmdbMovieDetails>(cancellationToken);

            // Cache the result
            if (movie != null)
            {
                _cache.Set(cacheKey, movie, CacheDuration);
                _logger.LogDebug("TMDB movie cached: {MovieId}", movieId);
            }

            return movie;
        }
        catch (Exception ex)
        {
            _logger.LogError("Error fetching TMDB movie: {MovieId} ({ErrorType})", movieId, ex.GetType().Name);
            return null;
        }
    }

    public async Task<TmdbSeriesDetails?> GetSeriesByExternalIdAsync(string externalId, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(externalId))
        {
            return null;
        }

        var language = GetLanguageCode();
        var cacheKey = $"{SeriesExternalCachePrefix}{externalId}:{language ?? "default"}";
        if (_cache.TryGetValue<TmdbSeriesDetails>(cacheKey, out var cachedSeries) && cachedSeries != null)
        {
            _logger.LogDebug("TMDB series cache hit for external ID: {ExternalId}", externalId);
            return cachedSeries;
        }

        try
        {
            var client = CreateClient();
            var languageParam = !string.IsNullOrEmpty(language) ? $"&language={language}" : "";
            
            // 1. Find the series ID using the external ID (IMDB)
            var findUrl = AppendApiKey($"{BaseUrl}/find/{Uri.EscapeDataString(externalId)}?external_source=imdb_id{languageParam}");
            _logger.LogDebug("Finding TMDB series by external ID: {ExternalId}", externalId);

            var findResponse = await client.GetAsync(findUrl, cancellationToken);
            if (!findResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("TMDB find failed: {StatusCode}", findResponse.StatusCode);
                return null;
            }

            var findResult = await findResponse.Content.ReadFromJsonAsync<TmdbFindResponse>(cancellationToken);
            var series = findResult?.TvResults.FirstOrDefault();

            if (series == null)
            {
                _logger.LogWarning("No TMDB series found for external ID: {ExternalId}", externalId);
                return null;
            }

            // 2. Fetch full series details to get the season list.
            var detailsUrl = AppendApiKey($"{BaseUrl}/tv/{series.Id}?{languageParam}");
            var detailsResponse = await client.GetAsync(detailsUrl, cancellationToken);
            
            if (!detailsResponse.IsSuccessStatusCode)
            {
                return null;
            }

            var fullDetails = await detailsResponse.Content.ReadFromJsonAsync<TmdbSeriesDetails>(cancellationToken);
            if (fullDetails == null) return null;

            // 3. Fetch episodes for regular seasons (SeasonNumber > 0) with bounded concurrency.
            if (fullDetails.Seasons != null)
            {
                using var gate = new SemaphoreSlim(MaxConcurrentSeasonFetches, MaxConcurrentSeasonFetches);
                var seasonTasks = fullDetails.Seasons
                    .Where(season => season.SeasonNumber > 0)
                    .Select(async season =>
                    {
                        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            var seasonUrl = AppendApiKey($"{BaseUrl}/tv/{series.Id}/season/{season.SeasonNumber}?{languageParam}");
                            var seasonResp = await client.GetAsync(seasonUrl, cancellationToken).ConfigureAwait(false);
                            if (seasonResp.IsSuccessStatusCode)
                            {
                                var seasonData = await seasonResp.Content.ReadFromJsonAsync<TmdbSeasonData>(cancellationToken).ConfigureAwait(false);
                                season.Episodes = seasonData?.Episodes;
                            }
                        }
                        finally
                        {
                            gate.Release();
                        }
                    });

                await Task.WhenAll(seasonTasks).ConfigureAwait(false);
            }

            _cache.Set(cacheKey, fullDetails, CacheDuration);
            return fullDetails;
        }
        catch (Exception ex)
        {
            _logger.LogError("Error fetching TMDB series by external ID: {ExternalId} ({ErrorType})", externalId, ex.GetType().Name);
            return null;
        }
    }

    public async Task<List<TmdbEpisode>?> GetSeasonEpisodesAsync(int seriesId, int seasonNumber, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return null;
        }

        try
        {
            var client = CreateClient();
            var language = GetLanguageCode();
            var languageParam = !string.IsNullOrEmpty(language) ? $"&language={language}" : "";
            var url = AppendApiKey($"{BaseUrl}/tv/{seriesId}/season/{seasonNumber}?{languageParam}");
            var response = await client.GetAsync(url, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var data = await response.Content.ReadFromJsonAsync<TmdbSeasonData>(cancellationToken);
                return data?.Episodes;
            }

            _logger.LogWarning("TMDB season fetch failed: {StatusCode} for series {SeriesId} season {Season}",
                response.StatusCode, seriesId, seasonNumber);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Error fetching TMDB season {SeasonNumber} for series {SeriesId} ({ErrorType})", seasonNumber, seriesId, ex.GetType().Name);
        }

        return null;
    }

    public async Task<string> GetImageBaseUrlAsync(CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(_imageBaseUrl))
        {
            return _imageBaseUrl;
        }

        if (!IsConfigured)
        {
            return DefaultImageBaseUrl;
        }

        await _configLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrEmpty(_imageBaseUrl))
            {
                return _imageBaseUrl;
            }

            var client = CreateClient();
            var url = AppendApiKey($"{BaseUrl}/configuration");

            var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to get TMDB configuration: {StatusCode}", response.StatusCode);
                return DefaultImageBaseUrl;
            }

            var config = await response.Content.ReadFromJsonAsync<TmdbConfigurationResponse>(cancellationToken);
            _imageBaseUrl = config?.Images.SecureBaseUrl ?? DefaultImageBaseUrl;

            return _imageBaseUrl;
        }
        catch (Exception ex)
        {
            _logger.LogError("Error fetching TMDB configuration ({ErrorType})", ex.GetType().Name);
            return DefaultImageBaseUrl;
        }
        finally
        {
            _configLock.Release();
        }
    }
}
