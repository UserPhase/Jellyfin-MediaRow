using System.Net.Http.Json;
using Jellyfin.Plugin.Mediarow.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Api;

public class EmbedarrClient : IEmbedarrClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<EmbedarrClient> _logger;

    public EmbedarrClient(IHttpClientFactory httpClientFactory, ILogger<EmbedarrClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public bool IsConfigured => !string.IsNullOrEmpty(GetBaseUrl());

    private string GetBaseUrl()
    {
        var url = MediarowPlugin.Instance?.Configuration.EmbedarrUrl ?? string.Empty;
        return url.TrimEnd('/');
    }

    private string? GetApiKey()
    {
        var key = MediarowPlugin.Instance?.Configuration.EmbedarrApiKey;
        return string.IsNullOrEmpty(key) ? null : key;
    }

    private HttpClient CreateClient()
    {
        var client = _httpClientFactory.CreateClient();
        var apiKey = GetApiKey();

        if (!string.IsNullOrEmpty(apiKey))
        {
            client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        }

        return client;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return false;
        }

        try
        {
            var client = CreateClient();
            var baseUrl = GetBaseUrl();

            // Try to reach the health endpoint or root
            var response = await client.GetAsync($"{baseUrl}/health", cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[Mediarow] Embedarr is not available ({ErrorType})", ex.GetType().Name);
            return false;
        }
    }

    public async Task<EmbedarrResponse?> AddMovieAsync(object id, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            _logger.LogDebug("Embedarr is not configured");
            return new EmbedarrResponse
            {
                Success = false,
                Error = "Embedarr is not configured"
            };
        }

        try
        {
            var client = CreateClient();
            var baseUrl = GetBaseUrl();

            var request = new EmbedarrAddRequest { Id = id };

            _logger.LogDebug("[Mediarow] Adding movie to Embedarr: {Id}", id);

            var response = await client.PostAsJsonAsync($"{baseUrl}/api/admin/library/movies", request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("[Mediarow] Embedarr movie request failed with HTTP {StatusCode}", (int)response.StatusCode);
                return new EmbedarrResponse
                {
                    Success = false,
                    Error = $"Embedarr request failed (HTTP {(int)response.StatusCode})."
                };
            }

            var result = await response.Content.ReadFromJsonAsync<EmbedarrResponse>(cancellationToken);
            _logger.LogDebug("[Mediarow] Embedarr added movie {Id}, files created: {Count}", id, result?.FilesCreated.Count ?? 0);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError("[Mediarow] Error calling Embedarr for movie {Id} ({ErrorType})", id, ex.GetType().Name);
            return new EmbedarrResponse
            {
                Success = false,
                Error = $"Embedarr request failed ({ex.GetType().Name})."
            };
        }
    }

    public async Task<EmbedarrResponse?> AddTvSeriesAsync(object id, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            _logger.LogDebug("Embedarr is not configured");
            return new EmbedarrResponse
            {
                Success = false,
                Error = "Embedarr is not configured"
            };
        }

        try
        {
            var client = CreateClient();
            var baseUrl = GetBaseUrl();

            var request = new EmbedarrAddRequest { Id = id };

            _logger.LogDebug("[Mediarow] Adding TV series to Embedarr: {Id}", id);

            var response = await client.PostAsJsonAsync($"{baseUrl}/api/admin/library/tv", request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("[Mediarow] Embedarr TV series request failed with HTTP {StatusCode}", (int)response.StatusCode);
                return new EmbedarrResponse
                {
                    Success = false,
                    Error = $"Embedarr request failed (HTTP {(int)response.StatusCode})."
                };
            }

            var result = await response.Content.ReadFromJsonAsync<EmbedarrResponse>(cancellationToken);
            _logger.LogDebug("[Mediarow] Embedarr added TV series {Id}, files created: {Count}", id, result?.FilesCreated.Count ?? 0);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError("[Mediarow] Error calling Embedarr for TV series {Id} ({ErrorType})", id, ex.GetType().Name);
            return new EmbedarrResponse
            {
                Success = false,
                Error = $"Embedarr request failed ({ex.GetType().Name})."
            };
        }
    }

    public async Task<EmbedarrResponse?> AddAnimeAsync(object id, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            _logger.LogDebug("Embedarr is not configured");
            return new EmbedarrResponse
            {
                Success = false,
                Error = "Embedarr is not configured"
            };
        }

        try
        {
            var client = CreateClient();
            var baseUrl = GetBaseUrl();

            var request = new EmbedarrAddRequest { Id = id };

            _logger.LogDebug("[Mediarow] Adding anime to Embedarr: {Id}", id);

            var response = await client.PostAsJsonAsync($"{baseUrl}/api/admin/library/anime", request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("[Mediarow] Embedarr anime request failed with HTTP {StatusCode}", (int)response.StatusCode);
                return new EmbedarrResponse
                {
                    Success = false,
                    Error = $"Embedarr request failed (HTTP {(int)response.StatusCode})."
                };
            }

            var result = await response.Content.ReadFromJsonAsync<EmbedarrResponse>(cancellationToken);
            _logger.LogDebug("[Mediarow] Embedarr added anime {Id}, files created: {Count}", id, result?.FilesCreated.Count ?? 0);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError("[Mediarow] Error calling Embedarr for anime {Id} ({ErrorType})", id, ex.GetType().Name);
            return new EmbedarrResponse
            {
                Success = false,
                Error = $"Embedarr request failed ({ex.GetType().Name})."
            };
        }
    }

    public async Task<EmbedarrUrlResponse?> GetMovieStreamUrlAsync(string imdbId, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            _logger.LogDebug("Embedarr is not configured");
            return null;
        }

        try
        {
            var client = CreateClient();
            var baseUrl = GetBaseUrl();

            _logger.LogDebug("[Mediarow] Getting stream URL for movie: {ImdbId}", imdbId);

            var response = await client.GetAsync($"{baseUrl}/api/url/movie/{imdbId}", cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("[Mediarow] Embedarr movie URL request failed with HTTP {StatusCode}", (int)response.StatusCode);
                return null;
            }

            var result = await response.Content.ReadFromJsonAsync<EmbedarrUrlResponse>(cancellationToken);
            _logger.LogDebug("[Mediarow] Got stream URL for movie {ImdbId} (hasUrl={HasUrl})", imdbId, !string.IsNullOrEmpty(result?.Url));
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError("[Mediarow] Error getting stream URL for movie {ImdbId} ({ErrorType})", imdbId, ex.GetType().Name);
            return null;
        }
    }

    public async Task<EmbedarrUrlResponse?> GetTvEpisodeStreamUrlAsync(string imdbId, int season, int episode, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            _logger.LogDebug("Embedarr is not configured");
            return null;
        }

        try
        {
            var client = CreateClient();
            var baseUrl = GetBaseUrl();

            _logger.LogDebug("[Mediarow] Getting stream URL for TV episode: {ImdbId} S{Season}E{Episode}", imdbId, season, episode);

            var response = await client.GetAsync($"{baseUrl}/api/url/tv/{imdbId}/{season}/{episode}", cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("[Mediarow] Embedarr TV URL request failed with HTTP {StatusCode}", (int)response.StatusCode);
                return null;
            }

            var result = await response.Content.ReadFromJsonAsync<EmbedarrUrlResponse>(cancellationToken);
            _logger.LogDebug("[Mediarow] Got stream URL for TV {ImdbId} S{Season}E{Episode} (hasUrl={HasUrl})",
                imdbId, season, episode, !string.IsNullOrEmpty(result?.Url));
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError("[Mediarow] Error getting stream URL for TV {ImdbId} S{Season}E{Episode} ({ErrorType})",
                imdbId, season, episode, ex.GetType().Name);
            return null;
        }
    }

    public async Task<EmbedarrUrlResponse?> GetAnimeStreamUrlAsync(string id, int episode, string audioType = "sub", CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            _logger.LogDebug("Embedarr is not configured");
            return null;
        }

        try
        {
            var client = CreateClient();
            var baseUrl = GetBaseUrl();

            _logger.LogDebug("[Mediarow] Getting stream URL for anime: {Id} E{Episode} ({AudioType})", id, episode, audioType);

            var response = await client.GetAsync($"{baseUrl}/api/url/anime/{id}/{episode}/{audioType}", cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("[Mediarow] Embedarr anime URL request failed with HTTP {StatusCode}", (int)response.StatusCode);
                return null;
            }

            var result = await response.Content.ReadFromJsonAsync<EmbedarrUrlResponse>(cancellationToken);
            _logger.LogDebug("[Mediarow] Got stream URL for anime {Id} E{Episode} (hasUrl={HasUrl})",
                id, episode, !string.IsNullOrEmpty(result?.Url));
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError("[Mediarow] Error getting stream URL for anime {Id} E{Episode} ({ErrorType})",
                id, episode, ex.GetType().Name);
            return null;
        }
    }
}
