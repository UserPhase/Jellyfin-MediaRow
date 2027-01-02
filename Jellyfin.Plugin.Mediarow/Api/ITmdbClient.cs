using Jellyfin.Plugin.Mediarow.Models;

namespace Jellyfin.Plugin.Mediarow.Api;

public interface ITmdbClient
{
    /// <summary>
    /// Search for movies by title.
    /// </summary>
    Task<IReadOnlyList<TmdbMovieResult>> SearchMoviesAsync(string query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get detailed movie information.
    /// </summary>
    Task<TmdbMovieDetails?> GetMovieDetailsAsync(int movieId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get series information by external ID (e.g. IMDB ID).
    /// </summary>
    Task<TmdbSeriesDetails?> GetSeriesByExternalIdAsync(string externalId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get episodes for a specific season of a TV series (includes per-episode runtime).
    /// </summary>
    Task<List<TmdbEpisode>?> GetSeasonEpisodesAsync(int seriesId, int seasonNumber, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get detailed person information by TMDB person ID.
    /// </summary>
    Task<TmdbPersonDetails?> GetPersonDetailsAsync(int personId, CancellationToken cancellationToken = default)
        => Task.FromResult<TmdbPersonDetails?>(null);

    /// <summary>
    /// Get combined movie and TV show credits for a TMDB person ID.
    /// </summary>
    Task<TmdbPersonCombinedCredits?> GetPersonCombinedCreditsAsync(int personId, CancellationToken cancellationToken = default)
        => Task.FromResult<TmdbPersonCombinedCredits?>(null);

    /// <summary>
    /// Search TMDB for a person by name (best-match fallback when a person has no TMDB ID yet).
    /// </summary>
    Task<TmdbPersonSearchResult?> SearchPersonByNameAsync(string name, CancellationToken cancellationToken = default)
        => Task.FromResult<TmdbPersonSearchResult?>(null);

    /// <summary>
    /// Get external IDs (IMDb, TVDB) for a TMDB TV series ID.
    /// </summary>
    Task<TmdbExternalIds?> GetSeriesExternalIdsAsync(int seriesId, CancellationToken cancellationToken = default)
        => Task.FromResult<TmdbExternalIds?>(null);

    /// <summary>
    /// Get the base URL for images.
    /// </summary>
    Task<string> GetImageBaseUrlAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if the client is configured with a valid API key.
    /// </summary>
    bool IsConfigured { get; }
}
