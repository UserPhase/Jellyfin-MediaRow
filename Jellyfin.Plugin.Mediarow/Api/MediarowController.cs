using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Api;

/// <summary>
/// Controller for Mediarow API endpoints.
/// </summary>
[ApiController]
[Route("Mediarow")]
public class MediarowController : ControllerBase
{
    private readonly DynamicItemCache _itemCache;
    private readonly SubtitleService _subtitleService;
    private readonly PersistenceService _persistenceService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<MediarowController> _logger;
    private readonly PlaybackItemResolver _playbackResolver;
    private readonly UserPermissionGuard _guard;
    private readonly SearchResultFactory? _searchResultFactory;
    private readonly IUserManager? _userManager;
    private readonly ILibraryManager? _libraryManager;
    private readonly VirtualResumeTracker? _resumeTracker;
    private readonly BoundedImageCache _imageCache;
    private readonly DynamicAioStreamsMediaSourceProvider? _nativeAioProvider;

    public MediarowController(
        DynamicItemCache itemCache,
        SubtitleService subtitleService,
        PersistenceService persistenceService,
        IHttpClientFactory httpClientFactory,
        ILogger<MediarowController> logger,
        PlaybackItemResolver playbackResolver,
        IMemoryCache memoryCache,
        UserPermissionGuard guard,
        SearchResultFactory? searchResultFactory = null, IUserManager? userManager = null,
        ILibraryManager? libraryManager = null, VirtualResumeTracker? resumeTracker = null,
        BoundedImageCache? imageCache = null,
        DynamicAioStreamsMediaSourceProvider? nativeAioProvider = null)
    {
        _guard = guard;
        _searchResultFactory = searchResultFactory;
        _userManager = userManager; _libraryManager = libraryManager;
        _resumeTracker = resumeTracker;
        _itemCache = itemCache;
        _subtitleService = subtitleService;
        _persistenceService = persistenceService;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _playbackResolver = playbackResolver;
        _memoryCache = memoryCache;
        _imageCache = imageCache ?? FallbackImageCache;
        _nativeAioProvider = nativeAioProvider;
    }

    private const int MaxCachedImageBytes = BoundedImageCache.DefaultMaxEntryBytes;
    private static readonly BoundedImageCache FallbackImageCache = new();
    private readonly IMemoryCache _memoryCache;

    private PluginConfiguration Config => MediarowPlugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Get a dynamic item by ID.
    /// </summary>
    [HttpGet("Items/{itemId}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<BaseItemDto> GetItem([FromRoute] Guid itemId)
    {
        var item = _itemCache.GetItem(itemId);
        if (item == null)
        {
            _logger.LogDebug("[Mediarow] Item not found in cache: {ItemId}", itemId);
            return NotFound();
        }

        UserAccessResult access = _guard.Resolve(User);
        if (!access.Succeeded || !_guard.CanView(access.Context!, item))
        {
            return NotFound();
        }

        _logger.LogDebug("[Mediarow] Returning cached item: {Name} ({Id})", item.Name, itemId);
        return Ok(VirtualItemProjection.WithoutUserData(item));
    }

    /// <summary>
    /// Get image for a dynamic item.
    /// </summary>
    [HttpGet("Items/{itemId}/Images/Primary")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetItemImage(
        [FromRoute] Guid itemId,
        CancellationToken cancellationToken)
    {
        if (AuthorizeDynamicAsset(itemId) is { } denial)
        {
            return denial;
        }

        var imageUrl = _itemCache.GetImageUrl(itemId);
        if (string.IsNullOrEmpty(imageUrl) || !OutboundHttpSecurity.TryValidateUri(imageUrl, out var initialUri))
        {
            _logger.LogDebug("[Mediarow] No valid image URL for item: {ItemId}", itemId);
            return NotFound();
        }

        // Posters rarely change; let the browser reuse them and keep recent ones in memory for other clients.
        Response.Headers.CacheControl = "private, max-age=86400";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        var imageCacheKey = "dynamic-image:" + initialUri.AbsoluteUri;
        if (_imageCache.TryGet(imageCacheKey, out var cachedImage) &&
            OutboundHttpSecurity.IsAllowedRasterImageContentType(cachedImage.ContentType))
        {
            return File(cachedImage.Data, cachedImage.ContentType);
        }

        try
        {
            using var client = _httpClientFactory.CreateClient(OutboundHttpSecurity.ImageClientName);
            client.Timeout = Timeout.InfiniteTimeSpan;
            var (response, _) = await OutboundHttpSecurity.SendWithValidatedRedirectsAsync(
                client,
                initialUri,
                (uri, _) => new HttpRequestMessage(HttpMethod.Get, uri),
                OutboundHttpSecurity.ImageRequestTimeout,
                cancellationToken).ConfigureAwait(false);

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("[Mediarow] Failed to fetch image for item {ItemId}: {Status}",
                        itemId, response.StatusCode);
                    Response.Headers.CacheControl = "no-store";
                    return NotFound();
                }

                var contentType = response.Content.Headers.ContentType?.MediaType;
                if (!OutboundHttpSecurity.IsAllowedRasterImageContentType(contentType))
                {
                    _logger.LogWarning("[Mediarow] Rejected unsupported image content type '{ContentType}' for item {ItemId}",
                        contentType ?? "none", itemId);
                    Response.Headers.CacheControl = "no-store";
                    return NotFound();
                }

                var imageData = await OutboundHttpSecurity.ReadBoundedBytesAsync(
                    response.Content,
                    OutboundHttpSecurity.MaxImageBytes,
                    OutboundHttpSecurity.ImageRequestTimeout,
                    cancellationToken).ConfigureAwait(false);

                if (imageData.Length <= MaxCachedImageBytes)
                {
                    _imageCache.Set(
                        imageCacheKey,
                        imageData,
                        contentType!,
                        TimeSpan.FromHours(1),
                        TimeSpan.FromHours(12));
                }

                return File(imageData, contentType!);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("[Mediarow] Error fetching image for item {ItemId} ({ErrorType})", itemId, ex.GetType().Name);
            Response.Headers.CacheControl = "no-store";
            return NotFound();
        }
    }

    /// <summary>
    /// Get subtitle for a dynamic item in WebVTT format.
    /// </summary>
    [HttpGet("Subtitles/{itemId}/{languageCode}.vtt")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSubtitleVtt(
        [FromRoute] Guid itemId,
        [FromRoute] string languageCode,
        CancellationToken cancellationToken)
    {
        if (AuthorizeDynamicAsset(itemId) is { } denial)
        {
            return denial;
        }

        var content = await _subtitleService.GetSubtitleContentAsync(itemId, languageCode, cancellationToken);
        if (content == null)
        {
            _logger.LogInformation("[Mediarow] Subtitle not found: {ItemId}, {Language}", itemId, languageCode);
            return NotFound();
        }

        _logger.LogDebug("[Mediarow] Serving VTT subtitle: {ItemId}, {Language}, ContentLength={Length}",
            itemId, languageCode, content.Length);

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Content(content, "text/vtt", Encoding.UTF8);
    }

    /// <summary>
    /// Get subtitle for a dynamic item in JSON TrackEvents format.
    /// Used by Jellyfin web player for custom subtitle rendering.
    /// </summary>
    [HttpGet("Subtitles/{itemId}/{languageCode}.js")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSubtitleJs(
        [FromRoute] Guid itemId,
        [FromRoute] string languageCode,
        CancellationToken cancellationToken)
    {
        if (AuthorizeDynamicAsset(itemId) is { } denial)
        {
            return denial;
        }

        var content = await _subtitleService.GetSubtitleContentAsync(itemId, languageCode, cancellationToken);
        if (content == null)
        {
            _logger.LogInformation("[Mediarow] Subtitle not found: {ItemId}, {Language}", itemId, languageCode);
            return NotFound();
        }

        // Convert WebVTT to TrackEvents JSON
        var trackEventsJson = SubtitleConverter.WebVttToTrackEvents(content);

        _logger.LogDebug("[Mediarow] Serving JS subtitle: {ItemId}, {Language}, ContentLength={Length}",
            itemId, languageCode, trackEventsJson.Length);

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Content(trackEventsJson, "application/json", Encoding.UTF8);
    }

    private IActionResult? AuthorizeDynamicAsset(Guid itemId)
    {
        var access = _guard.Resolve(User);
        if (!access.Succeeded)
        {
            return access.Failure == UserAccessFailure.Unauthenticated ? Unauthorized() : Forbid();
        }

        var session = access.Context!;
        var cached = _itemCache.GetItem(itemId);
        if (cached != null && !_guard.CanView(session, cached))
        {
            return NotFound();
        }

        var native = _libraryManager?.GetItemById(itemId);
        if (native != null && !CanViewNative(session, native, cached?.Type ?? native.GetBaseItemKind()))
        {
            return NotFound();
        }

        return null;
    }

    /// <summary>
    /// Persist a dynamic item to the library as a .strm file.
    /// </summary>
    /// <param name="itemId">The ID of the dynamic item to persist.</param>
    /// <returns>The path to the created item, or an error if persistence failed.</returns>
    [HttpPost("Persist/{itemId}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PersistItem(
        [FromRoute] Guid itemId,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizeItem(itemId, out var session, out var item, out var denial)) return denial;
        // Check if plugin and persistence are enabled
        if (!Config.Enabled || !Config.EnablePersistence)
        {
            _logger.LogWarning("[Mediarow] Persistence is not enabled");
            return BadRequest(new { Error = "Persistence is not enabled in plugin settings" });
        }

        // Get the item from cache
        _logger.LogInformation("[Mediarow] Persisting item: {Name} ({Type})", item.Name, item.Type);

        string? createdPath;

        try
        {
            // Shared catalog DTOs must not be passed to a service that enriches them in place.
            item = await EnrichForAuthorizationAsync(item, cancellationToken);
            var current = _guard.Resolve(User, session.UserId);
            if (!current.Succeeded || !_guard.CanView(current.Context!, item)) return NotFound();
            var existing = _persistenceService.FindExistingLibraryItem(item);
            if (existing != null && !CanViewNative(current.Context!, existing, item.Type))
                return NotFound();
            // Handle based on item type
            if (item.Type == BaseItemKind.Movie)
            {
                createdPath = await _persistenceService.PersistMovieAsync(item, cancellationToken);
            }
            else if (item.Type == BaseItemKind.Series)
            {
                createdPath = await _persistenceService.PersistSeriesAsync(item, cancellationToken);
            }
            else
            {
                _logger.LogWarning("[Mediarow] Cannot persist item type: {Type}", item.Type);
                return BadRequest(new { Error = $"Cannot persist item type: {item.Type}" });
            }

            if (createdPath == null)
            {
                current = _guard.Resolve(User, session.UserId);
                if (!current.Succeeded || !_guard.CanView(current.Context!, item)) return NotFound();
                existing = _persistenceService.FindExistingLibraryItem(item);
                if (existing != null && !CanViewNative(current.Context!, existing, item.Type)) return NotFound();
                _logger.LogDebug("[Mediarow] Item already exists in library or could not be created: {Name}", item.Name);
                return Ok(new { Message = "Item already exists in library", AlreadyExists = true });
            }

            // Add to the library if configured (series are imported directly with all episodes)
            await _persistenceService.AddToLibraryAsync(createdPath, item.Type, item);

            current = _guard.Resolve(User, session.UserId);
            if (!current.Succeeded || !_guard.CanView(current.Context!, item)) return NotFound();
            var persisted = _persistenceService.FindExistingLibraryItem(item);
            if (persisted != null && !CanViewNative(current.Context!, persisted, item.Type)) return NotFound();

            _logger.LogInformation("[Mediarow] Successfully persisted: {Name} to {Path}", item.Name, createdPath);
            return Ok(new { Message = "Item persisted successfully", Path = createdPath });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError("[Mediarow] Error persisting item {ItemId} ({ErrorType})", itemId, ex.GetType().Name);
            return StatusCode(502, new { Error = "The title could not be persisted. Check metadata connectivity and library-folder permissions." });
        }
    }

    [HttpPost("Playback/Resolve/{itemId}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResolvePlaybackItem(
        [FromRoute] Guid itemId,
        CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var context = ControllerContext?.HttpContext;
        var playId = PlaybackTrace.ForRequest(context, itemId);
        PlaybackTrace.Remember(itemId, playId);
        IActionResult? result = null;
        try
        {
            result = await ResolvePlaybackItemCoreAsync(itemId, cancellationToken).ConfigureAwait(false);
            if (result is OkObjectResult { Value: { } value } &&
                value.GetType().GetProperty("ItemId")?.GetValue(value) is Guid resolvedId)
            {
                PlaybackTrace.Remember(resolvedId, playId);
            }

            return result;
        }
        finally
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            PlaybackTrace.AddServerTiming(context, "mr-resolve", elapsed);
            _logger.LogDebug("[Mediarow] Play {PlayId}: resolve playback item {ItemId} returned {Status} in {Elapsed:F2} ms",
                playId, itemId, (result as IStatusCodeActionResult)?.StatusCode?.ToString() ?? (result == null ? "error" : "200"), elapsed);
        }
    }

    private async Task<IActionResult> ResolvePlaybackItemCoreAsync(Guid itemId, CancellationToken cancellationToken)
    {
        if (!TryAuthorizeItem(itemId, out var session, out var item, out var denial, recoverResumeSnapshot: true))
            return denial;
        if (item.Type == BaseItemKind.Episode)
            return await ResolveEpisodePlaybackAsync(item, session, cancellationToken).ConfigureAwait(false);

        if (item.Type is not (BaseItemKind.Movie or BaseItemKind.Series))
        {
            return BadRequest(new { Error = $"Cannot resolve playback for item type: {item.Type}" });
        }

        if (item.Type == BaseItemKind.Movie && _itemCache.GetItem(itemId) == null &&
            _libraryManager?.GetItemById(itemId) is Movie savedMovie)
            return CanViewNative(session, savedMovie, BaseItemKind.Movie)
                ? Ok(new { ItemId = savedMovie.Id, Resolved = true })
                : NotFound();

        if (Config.StreamProvider == StreamProvider.None)
        {
            if (_itemCache.GetItem(itemId) == null)
            {
                var existing = _persistenceService.FindExistingLibraryItem(item);
                if (existing == null)
                    return Accepted(new { Resolved = false, Message = "This saved title is unavailable. Find it in Search and try opening it again." });
                if (!CanViewNative(session, existing, item.Type)) return NotFound();
                return Ok(new { ItemId = existing.Id, Resolved = true });
            }
            return Ok(new { ItemId = item.Id, Resolved = true, BrowseOnly = true });
        }

        try
        {
            if (item.Type == BaseItemKind.Movie)
            {
                _nativeAioProvider?.PrefetchMovieStreams(item.ProviderIds?.GetValueOrDefault("Imdb"));
            }

            item = await EnrichForAuthorizationAsync(item, cancellationToken);
            if (item.Type == BaseItemKind.Movie)
            {
                _nativeAioProvider?.PrefetchMovieStreams(item.ProviderIds?.GetValueOrDefault("Imdb"));
            }

            var before = _guard.Resolve(User, session.UserId);
            if (!before.Succeeded || !_guard.CanView(before.Context!, item)) return NotFound();
            var existing = _persistenceService.FindExistingLibraryItem(item);
            if (existing != null && !CanViewNative(before.Context!, existing, item.Type)) return NotFound();
            var resolved = await _playbackResolver.ResolveAsync(
                PrivateCopy(item),
                cancellationToken,
                alreadyEnriched: _searchResultFactory != null,
                knownExisting: existing,
                existingChecked: true).ConfigureAwait(false);
            // Policies can change during preparation, and an existing native match may belong to a hidden library.
            var current = _guard.Resolve(User, session.UserId);
            if (!current.Succeeded || !_guard.CanView(current.Context!, _itemCache.GetItem(itemId) ?? item) ||
                (resolved != null && !CanViewNative(current.Context!, resolved, item.Type)))
                return NotFound();
            return resolved == null
                ? Accepted(new { Resolved = false, Message = "The title is waiting for Jellyfin's library scan. Try opening it again shortly." })
                : Ok(new { ItemId = resolved.Id, Resolved = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning("[Mediarow] Cannot resolve playback item {Id} ({ErrorType})", itemId, ex.GetType().Name);
            return BadRequest(new { Error = "This title cannot be prepared for playback. Check Mediarow persistence, metadata, and library settings." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            _logger.LogWarning("[Mediarow] Playback item creation failed for {Id} ({ErrorType})", itemId, ex.GetType().Name);
            return StatusCode(502, new { Error = "The title could not be prepared. Check metadata-provider connectivity and persistent-folder permissions." });
        }
    }

    private async Task<IActionResult> ResolveEpisodePlaybackAsync(BaseItemDto item, UserSessionContext session, CancellationToken cancellationToken)
    {
        if (_libraryManager?.GetItemById(item.Id) is Episode exact)
        {
            if (!CanViewNative(session, exact, BaseItemKind.Episode) ||
                (_libraryManager.GetItemById(exact.SeriesId) is Series parent && !CanViewNative(session, parent, BaseItemKind.Series)))
                return NotFound();
            if (!exact.IsMissingEpisode) return Ok(new { ItemId = exact.Id, Resolved = true });
        }

        var series = FindEpisodeSeries(item);
        if (series != null && !CanViewNative(session, series, BaseItemKind.Series)) return NotFound();

        if (series == null &&
            Config.StreamProvider == StreamProvider.AIOStreams &&
            Config.EnablePersistence &&
            item.ParentIndexNumber is int &&
            item.IndexNumber is int &&
            FindVirtualParentSeries(item) is { } virtualParent)
        {
            if (!_guard.CanView(session, virtualParent))
            {
                return NotFound();
            }

            try
            {
                var enrichedParent = await EnrichForAuthorizationAsync(virtualParent, cancellationToken).ConfigureAwait(false);
                var before = _guard.Resolve(User, session.UserId);
                if (!before.Succeeded || !_guard.CanView(before.Context!, enrichedParent)) return NotFound();

                series = await _playbackResolver.ResolveAsync(
                    PrivateCopy(enrichedParent),
                    cancellationToken,
                    alreadyEnriched: _searchResultFactory != null).ConfigureAwait(false) as Series;

                var current = _guard.Resolve(User, session.UserId);
                if (!current.Succeeded || (series != null && !CanViewNative(current.Context!, series, BaseItemKind.Series)))
                {
                    return NotFound();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or HttpRequestException)
            {
                _logger.LogWarning("[Mediarow] Could not materialize parent series for episode {Id} ({ErrorType})", item.Id, ex.GetType().Name);
            }
        }

        if (_libraryManager != null && series != null && item.ParentIndexNumber is int season && item.IndexNumber is int number)
        {
            var matches = _libraryManager.GetItemList(new InternalItemsQuery
            {
                ParentId = series.Id, Recursive = true, IncludeItemTypes = [BaseItemKind.Episode]
            }).OfType<Episode>().Where(episode => !episode.IsMissingEpisode && episode.SeriesId == series.Id &&
                episode.ParentIndexNumber == season && episode.IndexNumber == number).ToArray();
            var visible = matches.FirstOrDefault(episode => CanViewNative(session, episode, BaseItemKind.Episode));
            if (visible != null) return Ok(new { ItemId = visible.Id, Resolved = true });
            if (matches.Length != 0) return NotFound();
        }

        return Accepted(new { Resolved = false, Message = "This episode is not available in your library yet. Try again after the library scan, or open the series from Search and select the episode." });
    }

    private BaseItemDto? FindVirtualParentSeries(BaseItemDto episode)
    {
        if (episode.SeriesId is Guid seriesId && seriesId != Guid.Empty &&
            _itemCache.GetItem(seriesId) is { Type: BaseItemKind.Series } cached)
        {
            return cached;
        }

        var providerIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in new[] { "Imdb", "Tvdb", "Tmdb", "AniList" })
        {
            if (episode.ProviderIds?.GetValueOrDefault("Series" + provider) is { Length: > 0 } id)
            {
                providerIds[provider] = id;
            }
        }

        if (providerIds.Count == 0)
        {
            return null;
        }

        return new BaseItemDto
        {
            Id = episode.SeriesId is Guid sid && sid != Guid.Empty ? sid : Guid.NewGuid(),
            Type = BaseItemKind.Series,
            Name = episode.SeriesName,
            ProviderIds = providerIds
        };
    }

    private Series? FindEpisodeSeries(BaseItemDto item)
    {
        if (item.SeriesId is Guid seriesId && seriesId != Guid.Empty)
        {
            if (_libraryManager?.GetItemById(seriesId) is Series native) return native;
            if (_itemCache.GetItem(seriesId) is { Type: BaseItemKind.Series } cached &&
                _persistenceService.FindExistingLibraryItem(cached) is Series matched)
                return matched;
        }

        var providerIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in new[] { "Imdb", "Tvdb", "Tmdb", "AniList" })
        {
            if (item.ProviderIds?.GetValueOrDefault("Series" + provider) is { Length: > 0 } id)
                providerIds[provider] = id;
        }
        return _persistenceService.FindExistingLibraryItem(new BaseItemDto { Type = BaseItemKind.Series, ProviderIds = providerIds }) as Series;
    }

    private async Task<BaseItemDto> EnrichForAuthorizationAsync(BaseItemDto item, CancellationToken cancellationToken)
    {
        var copy = PrivateCopy(item);
        if (_searchResultFactory == null) return copy;
        return copy.Type switch
        {
            BaseItemKind.Movie => await _searchResultFactory.EnrichMovieDtoAsync(copy, cancellationToken),
            BaseItemKind.Series => await _searchResultFactory.EnrichSeriesDtoAsync(copy, cancellationToken),
            _ => copy
        };
    }

    private static BaseItemDto PrivateCopy(BaseItemDto item)
    {
        var copy = VirtualItemProjection.WithoutUserData(item);
        if (item.ProviderIds != null)
        {
            copy.ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase);
        }

        if (item.Genres != null)
        {
            copy.Genres = item.Genres.ToArray();
        }

        if (item.Tags != null)
        {
            copy.Tags = item.Tags.ToArray();
        }

        return copy;
    }

    private bool CanViewNative(UserSessionContext session, BaseItem item, BaseItemKind type)
    {
        var user = _userManager?.GetUserById(session.UserId);
        return _guard.CanView(session, new BaseItemDto { Id = item.Id, Type = type }) &&
            (_userManager == null || user != null && item.IsVisibleStandalone(user));
    }

    private bool TryAuthorizeItem(Guid itemId, out UserSessionContext session, out BaseItemDto item, out IActionResult denial,
        bool recoverResumeSnapshot = false)
    {
        session = null!;
        item = null!;
        Guid requested = Guid.Empty;
        if (Request.Query.TryGetValue("userId", out var supplied) && !Guid.TryParse(supplied.ToString(), out requested))
        { denial = BadRequest(new { Error = "Invalid userId." }); return false; }
        var access = _guard.Resolve(User, requested);
        if (!access.Succeeded)
        { denial = access.Failure == UserAccessFailure.Unauthenticated ? Unauthorized() : Forbid(); return false; }
        session = access.Context!;
        var candidate = _itemCache.GetItem(itemId) ??
            (recoverResumeSnapshot ? _resumeTracker?.GetTrackedItem(session.UserId, itemId) : null);
        if (candidate == null || !_guard.CanView(session, candidate))
        { denial = NotFound(); return false; }
        var native = _libraryManager?.GetItemById(itemId);
        if (native != null && !CanViewNative(session, native, candidate.Type))
        { denial = NotFound(); return false; }
        item = candidate;
        denial = null!;
        return true;
    }
}
