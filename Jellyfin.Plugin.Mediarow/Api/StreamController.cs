using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Data;
using Jellyfin.Plugin.Mediarow.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Authorization;
using Jellyfin.Plugin.Mediarow.Services;
using Jellyfin.Database.Implementations.Enums;

namespace Jellyfin.Plugin.Mediarow.Api;

/// <summary>
/// Controller for stream redirect endpoints.
/// These endpoints are referenced in .strm files and redirect to the actual stream URL
/// based on current plugin configuration.
/// </summary>
[ApiController]
[Authorize]
[Route("Mediarow/Stream")]
public class StreamController : ControllerBase
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<StreamController> _logger;
    private readonly UserPermissionGuard _guard;
    private readonly IUserManager _users;

    public StreamController(
        ILibraryManager libraryManager,
        ILogger<StreamController> logger,
        UserPermissionGuard guard,
        IUserManager users)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _guard = guard;
        _users = users;
    }

    protected virtual PluginConfiguration Config => MediarowPlugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Redirect to movie stream URL.
    /// </summary>
    /// <param name="imdbId">IMDB ID of the movie (e.g., tt1234567).</param>
    [HttpGet("movie/{imdbId}")]
    public IActionResult GetMovieStream([FromRoute] string imdbId)
    {
        _logger.LogDebug("[Mediarow] Stream request for movie: {ImdbId}", imdbId);

        // Find the movie in Jellyfin by IMDB ID
        var movie = FindItemByProviderId<Movie>("Imdb", imdbId);
        if (movie == null)
        {
            _logger.LogInformation("[Mediarow] Movie not found with IMDB ID: {ImdbId}", imdbId);
            return NotFound($"Movie not found: {imdbId}");
        }

        if (CheckAccess(movie) is { } denied) return denied;

        // Build stream URL from template
        var template = Config.DirectMovieUrlTemplate;
        var streamUrl = BuildMovieStreamUrl(movie);
        if (string.IsNullOrEmpty(streamUrl))
        {
            _logger.LogInformation("[Mediarow] No stream URL template configured for movies");
            return BadRequest("No movie stream URL template configured");
        }

        if (!TryValidateRedirectUrl(template, streamUrl, out var redirectUri))
        {
            _logger.LogWarning("[Mediarow] Rejected invalid movie redirect URL for {ItemId}", movie.Id);
            return BadRequest("Invalid movie stream redirect URL");
        }

        _logger.LogDebug("[Mediarow] Redirecting movie {ItemId}", movie.Id);
        return Redirect(redirectUri.AbsoluteUri);
    }

    /// <summary>
    /// Redirect to TV episode stream URL.
    /// </summary>
    /// <param name="imdbId">IMDB ID of the series.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    [HttpGet("tv/{imdbId}/{season:int}/{episode:int}")]
    public IActionResult GetTvStream(
        [FromRoute] string imdbId,
        [FromRoute] int season,
        [FromRoute] int episode)
    {
        _logger.LogDebug("[Mediarow] Stream request for TV: {ImdbId} S{Season}E{Episode}",
            imdbId, season, episode);

        // Find the series by IMDB ID
        var series = FindItemByProviderId<Series>("Imdb", imdbId);
        if (series == null)
        {
            _logger.LogInformation("[Mediarow] Series not found with IMDB ID: {ImdbId}", imdbId);
            return NotFound($"Series not found: {imdbId}");
        }

        if (CheckAccess(series) is { } deniedSeries) return deniedSeries;

        // Find the episode
        var episodeItem = FindEpisode(series, season, episode);
        if (episodeItem == null)
        {
            _logger.LogInformation("[Mediarow] Episode not found: {Series} S{Season}E{Episode}",
                series.Name, season, episode);
            return NotFound($"Episode not found: S{season}E{episode}");
        }

        if (CheckAccess(episodeItem) is { } deniedEpisode) return deniedEpisode;
        var template = Config.DirectTvUrlTemplate;
        var streamUrl = BuildTvStreamUrl(episodeItem, series, season, episode);
        if (string.IsNullOrEmpty(streamUrl))
        {
            _logger.LogInformation("[Mediarow] No stream URL template configured for TV");
            return BadRequest("No TV stream URL template configured");
        }

        if (!TryValidateRedirectUrl(template, streamUrl, out var redirectUri))
        {
            _logger.LogWarning("[Mediarow] Rejected invalid TV redirect URL for {ItemId}", episodeItem.Id);
            return BadRequest("Invalid TV stream redirect URL");
        }

        _logger.LogDebug("[Mediarow] Redirecting episode {ItemId}", episodeItem.Id);
        return Redirect(redirectUri.AbsoluteUri);
    }

    /// <summary>
    /// Redirect to anime episode stream URL.
    /// </summary>
    /// <param name="anilistId">AniList ID of the anime.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="audio">Audio track (sub/dub).</param>
    [HttpGet("anime/{anilistId}/{episode:int}/{audio}")]
    public IActionResult GetAnimeStream(
        [FromRoute] string anilistId,
        [FromRoute] int episode,
        [FromRoute] string audio)
    {
        _logger.LogDebug("[Mediarow] Stream request for anime: {AnilistId} E{Episode} {Audio}",
            anilistId, episode, audio);

        // Find the series by AniList ID
        var series = FindItemByProviderId<Series>("AniList", anilistId);
        if (series == null)
        {
            _logger.LogInformation("[Mediarow] Anime not found with AniList ID: {AnilistId}", anilistId);
            return NotFound($"Anime not found: {anilistId}");
        }

        if (CheckAccess(series) is { } deniedSeries) return deniedSeries;

        // Find the episode (anime typically uses Season 1)
        var episodeItem = FindEpisode(series, 1, episode);
        if (episodeItem == null)
        {
            _logger.LogInformation("[Mediarow] Anime episode not found: {Series} E{Episode}",
                series.Name, episode);
            return NotFound($"Episode not found: E{episode}");
        }

        if (CheckAccess(episodeItem) is { } deniedEpisode) return deniedEpisode;
        if (!IsValidAudioTrack(audio))
        {
            _logger.LogWarning("[Mediarow] Rejected invalid anime audio track for {ItemId}", episodeItem.Id);
            return BadRequest("Invalid audio track");
        }

        var template = Config.DirectAnimeUrlTemplate;
        var streamUrl = BuildAnimeStreamUrl(episodeItem, series, episode, audio);
        if (string.IsNullOrEmpty(streamUrl))
        {
            _logger.LogInformation("[Mediarow] No stream URL template configured for anime");
            return BadRequest("No anime stream URL template configured");
        }

        if (!TryValidateRedirectUrl(template, streamUrl, out var redirectUri))
        {
            _logger.LogWarning("[Mediarow] Rejected invalid anime redirect URL for {ItemId}", episodeItem.Id);
            return BadRequest("Invalid anime stream redirect URL");
        }

        _logger.LogDebug("[Mediarow] Redirecting anime episode {ItemId}", episodeItem.Id);
        return Redirect(redirectUri.AbsoluteUri);
    }

    private IActionResult? CheckAccess(BaseItem item)
    {
        Guid requested = Guid.Empty;
        if (Request.Query.TryGetValue("userId", out var supplied) &&
            (supplied.Count != 1 || !Guid.TryParse(supplied[0], out requested))) return Forbid();
        var resolved = _guard.Resolve(User, requested);
        if (!resolved.Succeeded)
            return resolved.Failure == UserAccessFailure.Unauthenticated ? Unauthorized() : Forbid();
        var user = _users.GetUserById(resolved.Context!.UserId);
        return user != null && !user.HasPermission(PermissionKind.IsDisabled) &&
            user.IsParentalScheduleAllowed() && item.IsVisibleStandalone(user) ? null : Forbid();
    }

    /// <summary>
    /// Find an item by provider ID.
    /// </summary>
    private T? FindItemByProviderId<T>(string providerName, string providerId) where T : BaseItem
    {
        // Map type to BaseItemKind
        BaseItemKind? itemKind = typeof(T).Name switch
        {
            nameof(Movie) => BaseItemKind.Movie,
            nameof(Series) => BaseItemKind.Series,
            _ => null
        };

        var query = new InternalItemsQuery
        {
            HasAnyProviderId = new Dictionary<string, string> { { providerName, providerId } },
            Recursive = true
        };

        if (itemKind.HasValue)
        {
            query.IncludeItemTypes = new[] { itemKind.Value };
        }

        var result = _libraryManager.GetItemsResult(query);
        return result.Items.FirstOrDefault() as T;
    }

    /// <summary>
    /// Find an episode by series, season, and episode number.
    /// </summary>
    private Episode? FindEpisode(Series series, int seasonNumber, int episodeNumber)
    {
        var query = new InternalItemsQuery
        {
            ParentId = series.Id,
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.Episode }
        };

        var episodes = _libraryManager.GetItemsResult(query);

        return episodes.Items
            .OfType<Episode>()
            .FirstOrDefault(e =>
                e.ParentIndexNumber == seasonNumber &&
                e.IndexNumber == episodeNumber);
    }

    /// <summary>
    /// Build stream URL for a movie using the configured template.
    /// </summary>
    private string? BuildMovieStreamUrl(Movie movie)
    {
        var template = Config.DirectMovieUrlTemplate;
        if (string.IsNullOrEmpty(template))
        {
            return null;
        }

        var providerIds = movie.ProviderIds ?? new Dictionary<string, string>();

        // Get preferred ID based on config
        var preferredId = GetPreferredId(providerIds, Config.MoviePreferredId);

        return template
            .Replace("{id}", EncodeTemplateValue(preferredId), StringComparison.OrdinalIgnoreCase)
            .Replace("{imdb}", EncodeTemplateValue(providerIds.GetValueOrDefault("Imdb", "")), StringComparison.OrdinalIgnoreCase)
            .Replace("{tmdb}", EncodeTemplateValue(providerIds.GetValueOrDefault("Tmdb", "")), StringComparison.OrdinalIgnoreCase)
            .Replace("{title}", EncodeTemplateValue(movie.Name), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Build stream URL for a TV episode using the configured template.
    /// </summary>
    private string? BuildTvStreamUrl(Episode episode, Series series, int season, int episodeNumber)
    {
        var template = Config.DirectTvUrlTemplate;
        if (string.IsNullOrEmpty(template))
        {
            return null;
        }

        var seriesProviderIds = series.ProviderIds ?? new Dictionary<string, string>();

        // Get preferred ID based on config
        var preferredId = GetPreferredId(seriesProviderIds, Config.TvShowPreferredId);

        return template
            .Replace("{id}", EncodeTemplateValue(preferredId), StringComparison.OrdinalIgnoreCase)
            .Replace("{imdb}", EncodeTemplateValue(seriesProviderIds.GetValueOrDefault("Imdb", "")), StringComparison.OrdinalIgnoreCase)
            .Replace("{tvdb}", EncodeTemplateValue(seriesProviderIds.GetValueOrDefault("Tvdb", "")), StringComparison.OrdinalIgnoreCase)
            .Replace("{tmdb}", EncodeTemplateValue(seriesProviderIds.GetValueOrDefault("Tmdb", "")), StringComparison.OrdinalIgnoreCase)
            .Replace("{season}", season.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{episode}", episodeNumber.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{title}", EncodeTemplateValue(episode.Name), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Build stream URL for an anime episode using the configured template.
    /// </summary>
    private string? BuildAnimeStreamUrl(Episode episode, Series series, int episodeNumber, string audio)
    {
        var template = Config.DirectAnimeUrlTemplate;
        if (string.IsNullOrEmpty(template))
        {
            return null;
        }

        var seriesProviderIds = series.ProviderIds ?? new Dictionary<string, string>();
        var episodeProviderIds = episode.ProviderIds ?? new Dictionary<string, string>();

        // Get preferred ID based on config
        var preferredId = GetPreferredId(seriesProviderIds, Config.AnimePreferredId);

        // Get absolute episode number if available
        var absoluteNumber = episodeProviderIds.GetValueOrDefault("AbsoluteNumber", episodeNumber.ToString(CultureInfo.InvariantCulture));

        return template
            .Replace("{id}", EncodeTemplateValue(preferredId), StringComparison.OrdinalIgnoreCase)
            .Replace("{imdb}", EncodeTemplateValue(seriesProviderIds.GetValueOrDefault("Imdb", "")), StringComparison.OrdinalIgnoreCase)
            .Replace("{tvdb}", EncodeTemplateValue(seriesProviderIds.GetValueOrDefault("Tvdb", "")), StringComparison.OrdinalIgnoreCase)
            .Replace("{anilist}", EncodeTemplateValue(seriesProviderIds.GetValueOrDefault("AniList", "")), StringComparison.OrdinalIgnoreCase)
            .Replace("{season}", "1", StringComparison.OrdinalIgnoreCase)
            .Replace("{episode}", episodeNumber.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{absolute}", EncodeTemplateValue(absoluteNumber), StringComparison.OrdinalIgnoreCase)
            .Replace("{audio}", EncodeTemplateValue(audio), StringComparison.OrdinalIgnoreCase)
            .Replace("{title}", EncodeTemplateValue(episode.Name), StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Regex SafeAudioTrackPattern = new("^[A-Za-z0-9_-]{1,32}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TemplatePlaceholderPattern = new(@"\{[A-Za-z0-9_]+\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static bool IsValidAudioTrack(string? audio) =>
        !string.IsNullOrWhiteSpace(audio) && SafeAudioTrackPattern.IsMatch(audio);

    internal static string EncodeTemplateValue(string? value) =>
        Uri.EscapeDataString(value ?? string.Empty);

    internal static bool TryValidateRedirectUrl(string? template, string? resolvedUrl, out Uri redirectUri)
    {
        redirectUri = null!;
        if (string.IsNullOrWhiteSpace(template) || string.IsNullOrWhiteSpace(resolvedUrl) ||
            !OutboundHttpSecurity.IsHeaderValueSafe(template) || !OutboundHttpSecurity.IsHeaderValueSafe(resolvedUrl))
        {
            return false;
        }

        var trimmedTemplate = template.Trim();
        var schemeSep = trimmedTemplate.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep <= 0)
        {
            return false;
        }

        var scheme = trimmedTemplate[..schemeSep];
        if (!scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var authorityStart = schemeSep + 3;
        var authorityEnd = trimmedTemplate.IndexOfAny(['/', '?', '#'], authorityStart);
        var authority = authorityEnd < 0 ? trimmedTemplate[authorityStart..] : trimmedTemplate[authorityStart..authorityEnd];
        if (string.IsNullOrWhiteSpace(authority) ||
            authority.IndexOfAny(['{', '}', '@']) >= 0)
        {
            return false;
        }

        var normalizedTemplate = TemplatePlaceholderPattern.Replace(trimmedTemplate, "placeholder");
        if (!Uri.TryCreate(normalizedTemplate, UriKind.Absolute, out var templateUri) ||
            templateUri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(templateUri.UserInfo) ||
            string.IsNullOrWhiteSpace(templateUri.DnsSafeHost))
        {
            return false;
        }

        if (!Uri.TryCreate(resolvedUrl.Trim(), UriKind.Absolute, out var candidateUri) ||
            candidateUri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(candidateUri.UserInfo) ||
            string.IsNullOrWhiteSpace(candidateUri.DnsSafeHost) ||
            !OutboundHttpSecurity.IsSameOrigin(templateUri, candidateUri))
        {
            return false;
        }

        redirectUri = candidateUri;
        return true;
    }

    /// <summary>
    /// Get the preferred provider ID based on configuration.
    /// </summary>
    private static string? GetPreferredId(Dictionary<string, string> providerIds, PreferredProviderId preference)
    {
        var fallbackOrder = preference switch
        {
            PreferredProviderId.Imdb => new[] { "Imdb", "Tmdb", "Tvdb" },
            PreferredProviderId.Tmdb => new[] { "Tmdb", "Imdb", "Tvdb" },
            PreferredProviderId.Tvdb => new[] { "Tvdb", "Imdb", "Tmdb" },
            PreferredProviderId.AniList => new[] { "AniList", "Tvdb", "Imdb" },
            _ => new[] { "Imdb", "Tmdb", "Tvdb" }
        };

        foreach (var provider in fallbackOrder)
        {
            if (providerIds.TryGetValue(provider, out var id) && !string.IsNullOrEmpty(id))
            {
                return id;
            }
        }

        return null;
    }
}
