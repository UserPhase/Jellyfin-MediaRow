using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Filters;

/// <summary>
/// Filter that intercepts item lookup requests and returns cached data
/// for dynamic (virtual) items that don't exist in Jellyfin's database.
/// Also triggers Embedarr/Persistence to add items to the library when user views item details.
/// </summary>
public class ItemLookupFilter : IAsyncActionFilter, IOrderedFilter
{
    private readonly DynamicItemCache _itemCache;
    private readonly SearchResultFactory _searchResultFactory;
    private readonly MediarowService _mediarowService;
    private readonly PersistenceService _persistenceService;
    private readonly IServerApplicationHost _serverApplicationHost;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IUserManager _userManager;
    private readonly VirtualResumeTracker _virtualResumeTracker;
    private readonly ILogger<ItemLookupFilter> _logger;
    private readonly DynamicAioStreamsMediaSourceProvider _nativeAioProvider;
    private readonly PlaybackItemResolver _playbackResolver;
    private readonly UserPermissionGuard _guard;
    private readonly EpisodeSyncService _episodeSync;
    private readonly PersonFilmographyService? _personFilmographyService;

    // Action names that look up individual items
    // UserLibrary.GetItem = /Users/{userId}/Items/{itemId}
    // UserLibrary.GetItemLegacy = legacy endpoint, same URL pattern
    // Items.GetItem = /Items/{itemId} (may not exist)
    private static readonly HashSet<string> ItemLookupActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "GetItem",
        "GetItemLegacy",
        "GetItemByNameType",
    };

    // Controllers that have item lookup
    private static readonly HashSet<string> ItemLookupControllers = new(StringComparer.OrdinalIgnoreCase)
    {
        "UserLibrary",
        "Items",
    };

    public ItemLookupFilter(
        DynamicItemCache itemCache,
        SearchResultFactory searchResultFactory,
        MediarowService mediarowService,
        PersistenceService persistenceService,
        IServerApplicationHost serverApplicationHost,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        IUserManager userManager,
        VirtualResumeTracker virtualResumeTracker,
        ILogger<ItemLookupFilter> logger,
        DynamicAioStreamsMediaSourceProvider nativeAioProvider,
        PlaybackItemResolver playbackResolver,
        UserPermissionGuard guard,
        EpisodeSyncService episodeSync,
        PersonFilmographyService? personFilmographyService = null)
    {
        _guard = guard;
        _episodeSync = episodeSync;
        _personFilmographyService = personFilmographyService;
        _itemCache = itemCache;
        _searchResultFactory = searchResultFactory;
        _mediarowService = mediarowService;
        _persistenceService = persistenceService;
        _serverApplicationHost = serverApplicationHost;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _userManager = userManager;
        _virtualResumeTracker = virtualResumeTracker;
        _logger = logger;
        _nativeAioProvider = nativeAioProvider;
        _playbackResolver = playbackResolver;
    }

    // Run before other filters
    public int Order => 0;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (MediarowPlugin.Instance?.Configuration is { Enabled: false })
        {
            await next();
            return;
        }

        var actionName = (context.ActionDescriptor as ControllerActionDescriptor)?.ActionName;
        var controllerName = (context.ActionDescriptor as ControllerActionDescriptor)?.ControllerName;

        if (string.Equals(controllerName, "Items", StringComparison.OrdinalIgnoreCase) &&
            actionName is "GetItems" or "GetItemsByUserIdLegacy")
        {
            if (await TryHandleGetItemsByIdsAsync(context, next))
            {
                return;
            }
        }

        // Check if this is an item lookup action on a relevant controller
        var isLookupAction = actionName != null &&
            ItemLookupActions.Contains(actionName) &&
            controllerName != null &&
            ItemLookupControllers.Contains(controllerName);

        if (!isLookupAction)
        {
            await next();
            return;
        }
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        // Try to get the item ID from the action arguments
        if (!context.ActionArguments.TryGetValue("itemId", out var itemIdObj) || itemIdObj is not Guid itemId)
        {
            await next();
            return;
        }

        // The user comes from the access token. A different userId argument is only honored for administrators;
        // otherwise Jellyfin's own action handles (and rejects) the request.
        Guid requestedUserId = context.ActionArguments.TryGetValue("userId", out var userIdObj) && userIdObj is Guid extractedUserId
            ? extractedUserId
            : Guid.Empty;
        UserAccessResult access = _guard.Resolve(context.HttpContext.User, requestedUserId);
        if (!access.Succeeded)
        {
            await next();
            return;
        }

        UserSessionContext session = access.Context!;
        Guid? userId = session.UserId;

        // Check if this is a dynamic item in our cache (or user-scoped resume snapshot after cache expiry/restart)
        var cachedItem = TryGetDynamicItemForUser(session.UserId, itemId, out var fromResumeSnapshot);
        if (cachedItem != null && SearchResultFactory.IsDynamicItem(cachedItem) && !_guard.CanView(session, cachedItem))
        {
            context.Result = new NotFoundResult();
            return;
        }

        var requestedMediaSourceId = (string?)null;

        var playbackConfig = MediarowPlugin.Instance?.Configuration;
        if (playbackConfig?.StreamProvider == StreamProvider.AIOStreams &&
            cachedItem != null &&
            SearchResultFactory.IsDynamicItem(cachedItem) &&
            cachedItem.Type is BaseItemKind.Movie or BaseItemKind.Series or BaseItemKind.Episode &&
            playbackConfig.EnablePersistence)
        {
            try
            {
                var resolution = await ResolveVirtualItemForAioStreamsAsync(
                    cachedItem,
                    session,
                    context.HttpContext.User,
                    fromResumeSnapshot,
                    context.HttpContext.RequestAborted);
                if (resolution.Denied)
                {
                    context.Result = new NotFoundResult();
                    return;
                }

                if (resolution.Item == null)
                {
                    context.Result = new ObjectResult(new { Error = resolution.NotReadyError ?? "The title is waiting for the Jellyfin library scan. Retry shortly." }) { StatusCode = 409 };
                    return;
                }

                itemId = resolution.Item.Id;
                context.ActionArguments["itemId"] = itemId;
                cachedItem = null;
            }
            catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or HttpRequestException)
            {
                _logger.LogWarning("[Mediarow] Cannot prepare details for item {Id} ({ErrorType})", itemId, ex.GetType().Name);
                context.Result = new ObjectResult(new { Error = "The title could not be prepared. Check persistence, library folders, and metadata settings." }) { StatusCode = 502 };
                return;
            }
        }

        if (cachedItem == null)
        {
            var mediaSourceIdStr = itemId.ToString("N");
            var directLibraryItem = _libraryManager.GetItemById(itemId);

            // Check if this is an AIOStreams MediaSource ID
            var aioMapping = directLibraryItem == null ? _itemCache.GetAIOStreamsMapping(mediaSourceIdStr) : null;
            if (aioMapping != null)
            {
                try
                {
                    directLibraryItem = _libraryManager.GetItemById(aioMapping.ItemId);
                    if (directLibraryItem != null && !_guard.CanView(session, new BaseItemDto { Id = directLibraryItem.Id }))
                    {
                        context.Result = new NotFoundResult();
                        return;
                    }
                    if (directLibraryItem == null || !_nativeAioProvider.IsMediarowItem(directLibraryItem) ||
                        await _nativeAioProvider.FindSourceAsync(directLibraryItem, mediaSourceIdStr, context.HttpContext.RequestAborted) == null)
                    {
                        _logger.LogWarning("[Mediarow] Stream alias {SourceId} is unavailable", mediaSourceIdStr);
                        context.Result = new NotFoundObjectResult(new { Error = "The selected stream expired. Reload the title." });
                        return;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("[Mediarow] Stream alias preparation failed ({ErrorType})", ex.GetType().Name);
                    context.Result = new ObjectResult(new { Error = "AIOStreams could not load stream choices. Check addon settings or retry." }) { StatusCode = 502 };
                    return;
                }

                // Jellyfin Web requests a version's source ID as an item ID. Keep the real owner identity
                // so playback and watch state use the library movie/episode, not an ephemeral stream.
                itemId = directLibraryItem.Id;
                context.ActionArguments["itemId"] = itemId;
            }

            // Check if this is a MediaSource ID that maps to an episode
            var episodeId = _itemCache.GetEpisodeIdForMediaSource(mediaSourceIdStr);
            if (episodeId.HasValue)
            {
                _logger.LogWarning("[Mediarow] ItemLookup: Resolved MediaSource ID {MediaSourceId} to Episode {EpisodeId}",
                    itemId, episodeId.Value);

                // Try cache first (for dynamic items)
                cachedItem = _itemCache.GetItem(episodeId.Value);
                if (cachedItem != null && !_guard.CanView(session, cachedItem))
                {
                    context.Result = new NotFoundResult();
                    return;
                }

                requestedMediaSourceId = mediaSourceIdStr;

                // If not in cache, check if it's a persisted anime episode in the library
                if (cachedItem == null)
                {
                    var libraryEpisode = _libraryManager.GetItemById(episodeId.Value) as Episode;
                    // Source aliases are item lookups too. Authorize the resolved owner before
                    // inspecting its STRM, enriching metadata or generating private stream URLs.
                    if (libraryEpisode != null && !_guard.CanView(session, new BaseItemDto
                        { Id = libraryEpisode.Id, Type = BaseItemKind.Episode }))
                    {
                        context.Result = new NotFoundResult();
                        return;
                    }
                    if (libraryEpisode != null && IsPersistedAnimeEpisode(libraryEpisode))
                    {
                        _logger.LogWarning("[Mediarow] ItemLookup: Found persisted anime episode for MediaSource ID");

                        // Build a BaseItemDto from the library episode
                        // We can't call next() because the request is for the MediaSource ID, not the episode ID
                        var dto = BuildBaseItemDtoFromEpisode(libraryEpisode, userId);

                        // Add MediaSources
                        await AddAnimeMediaSourcesToDto(dto, libraryEpisode, context.HttpContext.RequestAborted);

                        // Filter to just the requested MediaSource
                        if (dto.MediaSources != null && dto.MediaSources.Length > 0)
                        {
                            var selectedSource = dto.MediaSources.FirstOrDefault(s => s.Id == requestedMediaSourceId);
                            if (selectedSource != null)
                            {
                                dto.MediaSources = new[] { selectedSource };
                                _logger.LogWarning("[Mediarow] ItemLookup: Returning episode {Name} with MediaSource {Source}",
                                    libraryEpisode.Name, selectedSource.Name);
                            }
                        }

                        context.Result = new OkObjectResult(dto);
                        return;
                    }
                }
            }

            if (cachedItem == null)
            {
                // Check if this is a real persisted item that needs update checking
                var pluginConfig = MediarowPlugin.Instance?.Configuration;
                if (pluginConfig?.CheckForUpdatesOnView == true && pluginConfig?.EnablePersistence == true)
                {
                    _ = CheckPersistedItemForUpdatesAsync(itemId, context.HttpContext.RequestAborted);
                }

                // Check if this is a persisted item in the library
                var libraryItem = directLibraryItem;
                _logger.LogDebug("[Mediarow] ItemLookup persisted check: ItemId={Id}, Found={Found}, Type={Type}, Path={Path}",
                    itemId, libraryItem != null, libraryItem?.GetType().Name ?? "null", libraryItem?.Path ?? "null");

                // Handle AIOStreams for any persisted item (movie or episode)
                if (libraryItem != null && pluginConfig?.StreamProvider == StreamProvider.AIOStreams)
                {
                    // Check if this is a .strm file (our persisted item) or has our provider ID
                    var isPersistedItem = _nativeAioProvider.IsMediarowItem(libraryItem);
                    if (isPersistedItem)
                    {
                        _logger.LogDebug("[Mediarow] ItemLookup: Persisted item with AIOStreams provider, enriching with streams");

                        // Let Jellyfin handle the request first
                        var result = await next();
                        if (result.Exception is HttpRequestException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
                        {
                            _logger.LogWarning("[Mediarow] Native details preparation failed for {ItemId} ({ErrorType})", itemId, result.Exception.GetType().Name);
                            result.ExceptionHandled = true;
                            result.Result = new ObjectResult(new { Error = "AIOStreams could not load stream choices. Check addon settings or retry." }) { StatusCode = 502 };
                            return;
                        }

                        if (result.Result is ObjectResult { Value: BaseItemDto dto })
                        {
                            try
                            {
                                dto.MediaSources = libraryItem is Movie or Episode
                                    ? await _nativeAioProvider.GetDetailSourcesAsync(libraryItem, context.HttpContext.RequestAborted)
                                    : _nativeAioProvider.GetDetailSources(libraryItem);
                            }
                            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
                            {
                                dto.MediaSources = null;
                                _logger.LogDebug("[Mediarow] Stream choices unavailable for {ItemId} ({ErrorType})", itemId, ex.GetType().Name);
                            }

                            // Populate first-open cast/crew from already-fetched metadata cache without extra HTTP calls
                            // or DB writes while Jellyfin's background NFO/metadata refresh catches up.
                            if (libraryItem is Movie && (dto.People == null || dto.People.Length == 0) &&
                                _itemCache.GetTitlePeople(libraryItem.ProviderIds) is { Length: > 0 } cachedPeople)
                            {
                                dto.People = cachedPeople;
                            }
                        }

                        var detailsPlayId = PlaybackTrace.ForRequest(context.HttpContext, itemId);
                        PlaybackTrace.Remember(itemId, detailsPlayId);
                        _logger.LogDebug("[Mediarow] Play {PlayId}: AIOStreams details for item {ItemId} ({Type}) in {Elapsed:F2} ms",
                            detailsPlayId, itemId, libraryItem.GetType().Name, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                        return;
                    }
                }

                // Handle anime multi-audio for Direct mode
                if (pluginConfig?.StreamProvider == StreamProvider.Direct && libraryItem is Episode episode)
                {
                    var isPersistedAnime = IsPersistedAnimeEpisode(episode);
                    _logger.LogDebug("[Mediarow] ItemLookup: Episode check - IsPersistedAnime={IsAnime}", isPersistedAnime);

                    if (isPersistedAnime)
                    {
                        // Let Jellyfin handle the request first
                        var result = await next();

                        // Then add MediaSources to the response for anime version selector
                        if (result.Result is ObjectResult objResult && objResult.Value is BaseItemDto dto)
                        {
                            await AddAnimeMediaSourcesToDto(dto, episode, context.HttpContext.RequestAborted);
                            _logger.LogDebug("[Mediarow] Added {Count} MediaSources to persisted anime episode {Name}",
                                dto.MediaSources?.Length ?? 0, dto.Name);
                        }
                        return;
                    }
                }

                // Not a dynamic item, let Jellyfin handle it
                var nativeExecuted = await next().ConfigureAwait(false);
                if (libraryItem is Person &&
                    _personFilmographyService != null &&
                    nativeExecuted.Exception is null &&
                    nativeExecuted.Result is ObjectResult { Value: BaseItemDto nativePersonDto })
                {
                    _personFilmographyService.EnsureFilmographySectionCounts(nativePersonDto, session.Rules);
                }

                if (playbackConfig?.StreamProvider == StreamProvider.AIOStreams && libraryItem is Series persistedSeries)
                {
                    var seriesPlayId = PlaybackTrace.ForRequest(context.HttpContext, itemId);
                    PlaybackTrace.Remember(itemId, seriesPlayId);
                    _nativeAioProvider.PrefetchSeriesFirstEpisodeStreams(persistedSeries);
                    _logger.LogDebug("[Mediarow] Play {PlayId}: AIOStreams details for item {ItemId} (Series) in {Elapsed:F2} ms",
                        seriesPlayId, itemId, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                return;
            }
        }

        // Verify this is actually a dynamic item by checking for our provider ID
        // This prevents returning cached items when GUIDs collide with real items
        if (!SearchResultFactory.IsDynamicItem(cachedItem))
        {
            _logger.LogDebug("[Mediarow] Cached item {Id} does not have Mediarow provider ID, passing to Jellyfin",
                itemId);
            await next();
            return;
        }

        _logger.LogDebug("[Mediarow] ItemLookup: Returning cached item: {Name} ({Id}), Type={Type}, HasMediaSources={HasSources}, MediaSourceCount={Count}",
            cachedItem.Name, itemId, cachedItem.Type, cachedItem.MediaSources != null, cachedItem.MediaSources?.Length ?? 0);

        // Log MediaSource details for episodes to debug playback issues
        if (cachedItem.Type == BaseItemKind.Episode && cachedItem.MediaSources != null)
        {
            foreach (var source in cachedItem.MediaSources)
            {
                _logger.LogDebug("[Mediarow] Episode MediaSource: Id={Id}, Name={Name}, SupportsDirectPlay={DirectPlay}",
                    source.Id, source.Name, source.SupportsDirectPlay);
            }
        }

        // If this was a MediaSource ID lookup, filter to only that MediaSource
        MediaSourceInfo[]? selectedSources = null;
        if (!string.IsNullOrEmpty(requestedMediaSourceId) && cachedItem.MediaSources != null)
        {
            var selectedSource = cachedItem.MediaSources.FirstOrDefault(s => s.Id == requestedMediaSourceId);
            if (selectedSource != null)
            {
                _logger.LogDebug("[Mediarow] Filtering to requested MediaSource: {Name} ({Id})",
                    selectedSource.Name, selectedSource.Id);
                selectedSources = new[] { selectedSource };
            }
        }

        // Enrich with full details based on item type
        var config = MediarowPlugin.Instance?.Configuration;
        var shouldTriggerEmbedarr = config?.CreateMediaOnView == true &&
                                    config?.StreamProvider == StreamProvider.Embedarr;
        var shouldTriggerPersistence = config?.EnablePersistence == true;

        if (!fromResumeSnapshot)
        {
            if (cachedItem.Type == BaseItemKind.Movie)
            {
                cachedItem = await _searchResultFactory.EnrichMovieDtoAsync(cachedItem, context.HttpContext.RequestAborted);
                // Trigger Embedarr in background (fire-and-forget) to add to library - if enabled and using Embedarr provider
                if (shouldTriggerEmbedarr)
                {
                    _ = TriggerEmbedarrAsync(cachedItem);
                }
                // Trigger persistence in background (fire-and-forget) to create .strm files - if enabled
                if (shouldTriggerPersistence)
                {
                    _ = TriggerPersistenceAsync(cachedItem);
                }
            }
            else if (cachedItem.Type == BaseItemKind.Series)
            {
                cachedItem = await _searchResultFactory.EnrichSeriesDtoAsync(cachedItem, context.HttpContext.RequestAborted);
                // Trigger Embedarr in background (fire-and-forget) to add to library - if enabled and using Embedarr provider
                if (shouldTriggerEmbedarr)
                {
                    _ = TriggerEmbedarrAsync(cachedItem);
                }
                // Trigger persistence in background (fire-and-forget) to create .strm files - if enabled
                if (shouldTriggerPersistence)
                {
                    _ = TriggerPersistenceAsync(cachedItem);
                }
                // Check for new episodes in already-persisted series (fire-and-forget)
                if (config?.CheckForUpdatesOnView == true && config?.EnablePersistence == true)
                {
                    _ = TriggerSeriesUpdateAsync(cachedItem);
                }
            }
            else if (cachedItem.Type == BaseItemKind.Person && _personFilmographyService != null)
            {
                cachedItem = await _personFilmographyService.EnrichPersonDtoAsync(cachedItem, context.HttpContext.RequestAborted);
            }
        }

        // Enrichment above only adds shared metadata to the cache entry. Everything below is request- or
        // user-specific, so it goes on a private copy and the shared instance is never mutated.
        cachedItem = VirtualItemProjection.WithoutUserData(cachedItem);
        if (cachedItem.Type == BaseItemKind.Person && _personFilmographyService != null)
        {
            _personFilmographyService.EnsureFilmographySectionCounts(cachedItem, session.Rules);
        }
        if (selectedSources != null)
        {
            cachedItem.MediaSources = selectedSources;
        }

        // Virtual-only items remain browse-only until they have a native library identity.
        if (cachedItem.Type is BaseItemKind.Episode or BaseItemKind.Movie &&
            config?.StreamProvider == StreamProvider.AIOStreams)
        {
            cachedItem.MediaSources = [];
        }

        // For persisted items also in cache, use real UserData from database.
        // For virtual-only items, fall back to the user-scoped resume tracker so home/continue-watching
        // surfaces the exact last position instead of zero.
        if (userId.HasValue)
        {
            var libraryItem = _libraryManager.GetItemById(itemId);
            if (libraryItem != null)
            {
                var user = _userManager?.GetUserById(userId.Value);
                if (user != null)
                {
                    var userData = _userDataManager.GetUserData(user, libraryItem);
                    if (userData != null)
                    {
                        cachedItem.UserData = new UserItemDataDto
                        {
                            Key = libraryItem.GetUserDataKeys().FirstOrDefault() ?? itemId.ToString("N"),
                            PlaybackPositionTicks = userData.PlaybackPositionTicks,
                            PlayCount = userData.PlayCount,
                            IsFavorite = userData.IsFavorite,
                            Played = userData.Played,
                            LastPlayedDate = userData.LastPlayedDate
                        };
                    }
                }
            }
            else
            {
                cachedItem.UserData = _virtualResumeTracker?.GetUserData(userId.Value, itemId);
            }
        }

        // Return our cached item directly
        context.Result = new OkObjectResult(cachedItem);
    }

    private async Task<bool> TryHandleGetItemsByIdsAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if ((context.ActionArguments.TryGetValue("searchTerm", out var searchObj) && searchObj is string searchTerm && !string.IsNullOrWhiteSpace(searchTerm)) ||
            (context.ActionArguments.TryGetValue("parentId", out var parentObj) && parentObj is Guid parentId && parentId != Guid.Empty))
        {
            return false;
        }

        if (!context.ActionArguments.TryGetValue("ids", out var idsObj) || idsObj == null)
        {
            return false;
        }

        Guid[] requestedIds = idsObj switch
        {
            Guid[] array => array,
            IEnumerable<Guid> enumerable => enumerable.ToArray(),
            _ => Array.Empty<Guid>()
        };
        if (requestedIds.Length == 0)
        {
            return false;
        }

        Guid requestedUserId = context.ActionArguments.TryGetValue("userId", out var userIdObj) && userIdObj is Guid extractedUserId
            ? extractedUserId
            : Guid.Empty;
        UserAccessResult access = _guard.Resolve(context.HttpContext.User, requestedUserId);
        if (!access.Succeeded)
        {
            return false;
        }

        UserSessionContext session = access.Context!;

        var resolvedCandidates = new Dictionary<Guid, (BaseItemDto Item, bool FromResumeSnapshot)>();
        foreach (var id in requestedIds)
        {
            if (resolvedCandidates.ContainsKey(id))
            {
                continue;
            }

            var candidate = TryGetDynamicItemForUser(session.UserId, id, out var fromResumeSnapshot);
            if (candidate != null && SearchResultFactory.IsDynamicItem(candidate))
            {
                resolvedCandidates[id] = (candidate, fromResumeSnapshot);
            }
        }

        if (resolvedCandidates.Count == 0)
        {
            return false;
        }

        var config = MediarowPlugin.Instance?.Configuration;
        if (config?.StreamProvider == StreamProvider.AIOStreams && config.EnablePersistence)
        {
            var resolvedIds = new List<Guid>(requestedIds.Length);
            foreach (var id in requestedIds)
            {
                if (!resolvedCandidates.TryGetValue(id, out var entry))
                {
                    resolvedIds.Add(id);
                    continue;
                }

                var (cached, fromResumeSnapshot) = entry;
                if (!_guard.CanView(session, cached))
                {
                    continue;
                }

                if (cached.Type is not (BaseItemKind.Movie or BaseItemKind.Series or BaseItemKind.Episode))
                {
                    resolvedIds.Add(id);
                    continue;
                }

                try
                {
                    var resolution = await ResolveVirtualItemForAioStreamsAsync(
                        cached,
                        session,
                        context.HttpContext.User,
                        fromResumeSnapshot,
                        context.HttpContext.RequestAborted);
                    if (resolution.Denied)
                    {
                        continue;
                    }

                    if (resolution.Item == null)
                    {
                        context.Result = new ObjectResult(new { Error = resolution.NotReadyError ?? "The title is waiting for the Jellyfin library scan. Retry shortly." }) { StatusCode = 409 };
                        return true;
                    }

                    resolvedIds.Add(resolution.Item.Id);
                }
                catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or HttpRequestException)
                {
                    _logger.LogWarning("[Mediarow] Cannot prepare batch lookup item {Id} ({ErrorType})", id, ex.GetType().Name);
                    context.Result = new ObjectResult(new { Error = "The title could not be prepared. Check persistence, library folders, and metadata settings." }) { StatusCode = 502 };
                    return true;
                }
            }

            if (resolvedIds.Count == 0)
            {
                context.Result = new OkObjectResult(new QueryResult<BaseItemDto>
                {
                    Items = Array.Empty<BaseItemDto>(),
                    TotalRecordCount = 0
                });
                return true;
            }

            context.ActionArguments["ids"] = resolvedIds.ToArray();
            var executed = await next();
            if (executed.Result is ObjectResult { Value: QueryResult<BaseItemDto> queryResult } && queryResult.Items != null)
            {
                foreach (var dto in queryResult.Items)
                {
                    var libraryItem = _libraryManager.GetItemById(dto.Id);
                    if (libraryItem != null && _nativeAioProvider.IsMediarowItem(libraryItem))
                    {
                        try
                        {
                            dto.MediaSources = _nativeAioProvider.GetDetailSources(libraryItem);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
                        {
                            dto.MediaSources = null;
                            _logger.LogDebug("[Mediarow] Stream choices unavailable for {ItemId} ({ErrorType})", dto.Id, ex.GetType().Name);
                        }
                    }
                }
            }

            return true;
        }

        // Non-AIOStreams or browse-only mode: return visible virtual DTOs merged with any real library items.
        var nativeIds = new List<Guid>();
        var virtualItems = new List<BaseItemDto>();
        foreach (var id in requestedIds)
        {
            if (!resolvedCandidates.TryGetValue(id, out var entry))
            {
                nativeIds.Add(id);
                continue;
            }

            var cached = entry.Item;
            if (!_guard.CanView(session, cached))
            {
                continue;
            }

            var detached = VirtualItemProjection.WithoutUserData(cached);
            if (detached.Type is BaseItemKind.Episode or BaseItemKind.Movie &&
                config?.StreamProvider == StreamProvider.AIOStreams)
            {
                detached.MediaSources = [];
            }

            detached.UserData = _virtualResumeTracker?.GetUserData(session.UserId, id);
            virtualItems.Add(detached);
        }

        if (nativeIds.Count == 0)
        {
            context.Result = new OkObjectResult(new QueryResult<BaseItemDto>(0, virtualItems.Count, virtualItems.ToArray()));
            return true;
        }

        context.ActionArguments["ids"] = nativeIds.ToArray();
        var nativeExecuted = await next();
        if (nativeExecuted.Exception == null &&
            nativeExecuted.Result is ObjectResult { Value: QueryResult<BaseItemDto> nativeResult })
        {
            var merged = (nativeResult.Items ?? Array.Empty<BaseItemDto>()).Concat(virtualItems).ToArray();
            nativeExecuted.Result = new OkObjectResult(new QueryResult<BaseItemDto>(0, merged.Length, merged));
        }

        return true;
    }

    private readonly record struct VirtualResolutionResult(BaseItem? Item, bool Denied, string? NotReadyError);

    private BaseItemDto? TryGetDynamicItemForUser(Guid userId, Guid itemId, out bool fromResumeSnapshot)
    {
        var cached = _itemCache.GetItem(itemId);
        if (cached != null)
        {
            fromResumeSnapshot = false;
            return cached;
        }

        var tracked = _virtualResumeTracker?.GetTrackedItem(userId, itemId);
        if (tracked != null && SearchResultFactory.IsDynamicItem(tracked) && _libraryManager.GetItemById(itemId) == null)
        {
            fromResumeSnapshot = true;
            return tracked;
        }

        fromResumeSnapshot = false;
        return null;
    }

    private async Task<VirtualResolutionResult> ResolveVirtualItemForAioStreamsAsync(
        BaseItemDto cachedItem,
        UserSessionContext session,
        ClaimsPrincipal userPrincipal,
        bool fromResumeSnapshot,
        CancellationToken cancellationToken)
    {
        if (cachedItem.Type == BaseItemKind.Episode)
        {
            if (cachedItem.ParentIndexNumber is not int seasonNumber || cachedItem.IndexNumber is not int episodeNumber)
            {
                return new VirtualResolutionResult(null, Denied: false, "This virtual episode must be prepared from its series before playback.");
            }

            BaseItem? resolvedSeries;
            if (cachedItem.SeriesId is Guid directSeriesId && directSeriesId != Guid.Empty &&
                _libraryManager.GetItemById(directSeriesId) is Series directSeries)
            {
                resolvedSeries = directSeries;
            }
            else
            {
                var parentSeries = ResolveVirtualParentSeries(cachedItem, session.UserId);
                if (parentSeries == null)
                {
                    return new VirtualResolutionResult(null, Denied: false, "This virtual episode must be prepared from its series before playback.");
                }

                if (!_guard.CanView(session, parentSeries))
                {
                    return new VirtualResolutionResult(null, Denied: true, null);
                }

                if (_playbackResolver == null)
                {
                    return new VirtualResolutionResult(null, Denied: false, "This virtual episode must be prepared from its series before playback.");
                }

                resolvedSeries = await _playbackResolver.ResolveAsync(parentSeries, cancellationToken);
                if (resolvedSeries == null)
                {
                    return new VirtualResolutionResult(null, Denied: false, "The title is waiting for the Jellyfin library scan. Retry shortly.");
                }
            }

            var seriesCheck = VerifyResolvedItemVisibility(resolvedSeries, BaseItemKind.Series, session, userPrincipal);
            if (seriesCheck.Denied)
            {
                return seriesCheck;
            }

            var resolvedEpisode = _libraryManager.GetItemsResult(new InternalItemsQuery
                {
                    ParentId = resolvedSeries.Id,
                    Recursive = true,
                    IncludeItemTypes = [BaseItemKind.Episode]
                }).Items
                .OfType<Episode>()
                .FirstOrDefault(episode => !episode.IsMissingEpisode &&
                    episode.ParentIndexNumber == seasonNumber &&
                    episode.IndexNumber == episodeNumber);

            if (resolvedEpisode == null)
            {
                return new VirtualResolutionResult(null, Denied: false, "The title is waiting for the Jellyfin library scan. Retry shortly.");
            }

            return VerifyResolvedItemVisibility(resolvedEpisode, BaseItemKind.Episode, session, userPrincipal);
        }

        if (_playbackResolver == null)
        {
            return new VirtualResolutionResult(null, Denied: false, "The title is waiting for the Jellyfin library scan. Retry shortly.");
        }

        if (cachedItem.Type == BaseItemKind.Movie)
        {
            _nativeAioProvider.PrefetchMovieStreams(cachedItem.ProviderIds?.GetValueOrDefault("Imdb"));
        }

        var resolveInput = fromResumeSnapshot ? VirtualItemProjection.WithoutUserData(cachedItem) : cachedItem;
        var resolved = await _playbackResolver.ResolveAsync(
            resolveInput,
            cancellationToken,
            alreadyEnriched: fromResumeSnapshot && cachedItem.Type == BaseItemKind.Movie);
        if (resolved == null)
        {
            return new VirtualResolutionResult(null, Denied: false, "The title is waiting for the Jellyfin library scan. Retry shortly.");
        }

        return VerifyResolvedItemVisibility(resolved, cachedItem.Type, session, userPrincipal);
    }

    private VirtualResolutionResult VerifyResolvedItemVisibility(
        BaseItem resolved,
        BaseItemKind itemType,
        UserSessionContext session,
        ClaimsPrincipal userPrincipal)
    {
        var current = _guard.Resolve(userPrincipal, session.UserId);
        var currentUser = _userManager?.GetUserById(session.UserId);
        if (!current.Succeeded ||
            !_guard.CanView(current.Context!, new BaseItemDto { Id = resolved.Id, Type = itemType }) ||
            (_userManager != null && (currentUser == null || !resolved.IsVisibleStandalone(currentUser))))
        {
            return new VirtualResolutionResult(null, Denied: true, null);
        }

        return new VirtualResolutionResult(resolved, Denied: false, null);
    }

    private BaseItemDto? ResolveVirtualParentSeries(BaseItemDto episode, Guid userId)
    {
        if (episode.SeriesId is Guid seriesId && seriesId != Guid.Empty)
        {
            if (_itemCache.GetItem(seriesId) is { Type: BaseItemKind.Series } cached)
            {
                return VirtualItemProjection.WithoutUserData(cached);
            }

            if (_virtualResumeTracker?.GetTrackedItem(userId, seriesId) is { Type: BaseItemKind.Series } tracked &&
                SearchResultFactory.IsDynamicItem(tracked))
            {
                return VirtualItemProjection.WithoutUserData(tracked);
            }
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
            OfficialRating = episode.OfficialRating,
            CustomRating = episode.CustomRating,
            Tags = episode.Tags?.ToArray(),
            Genres = episode.Genres?.ToArray(),
            ProviderIds = providerIds
        };
    }

    /// <summary>
    /// Trigger Embedarr to add the item to the library in the background.
    /// This ensures the item is available for streaming when user clicks play.
    /// </summary>
    private async Task TriggerEmbedarrAsync(BaseItemDto item)
    {
        try
        {
            // Skip if already added to Embedarr
            if (_itemCache.IsAddedToEmbedarr(item.Id))
            {
                _logger.LogDebug("[Mediarow] Item {Name} already added to Embedarr, skipping", item.Name);
                return;
            }

            _logger.LogDebug("[Mediarow] Triggering Embedarr for: {Name} ({Id})", item.Name, item.Id);

            var result = await _mediarowService.AddToEmbedarrAsync(item);

            if (result?.Success == true)
            {
                _itemCache.MarkAddedToEmbedarr(item.Id);
                _logger.LogDebug("[Mediarow] Successfully added {Name} to Embedarr", item.Name);
            }
            else
            {
                _logger.LogDebug("[Mediarow] Failed to add {Name} to Embedarr: {Error}",
                    item.Name, result?.Error ?? "Unknown error");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Mediarow] Error triggering Embedarr for {Name}", item.Name);
        }
    }

    /// <summary>
    /// Trigger persistence to create .strm files for the item in the background.
    /// This ensures the item is added to the Jellyfin library when user views item details.
    /// </summary>
    private async Task TriggerPersistenceAsync(BaseItemDto item)
    {
        try
        {
            // Skip if already persisted
            if (_itemCache.IsAddedToEmbedarr(item.Id)) // Reuse the "added" tracking
            {
                _logger.LogDebug("[Mediarow] Item {Name} already persisted, skipping", item.Name);
                return;
            }

            _logger.LogInformation("[Mediarow] Triggering persistence for: {Name} ({Id})", item.Name, item.Id);

            string? createdPath = null;

            if (item.Type == BaseItemKind.Movie)
            {
                createdPath = await _persistenceService.PersistMovieAsync(item);
            }
            else if (item.Type == BaseItemKind.Series)
            {
                createdPath = await _persistenceService.PersistSeriesAsync(item);
            }

            if (!string.IsNullOrEmpty(createdPath))
            {
                _itemCache.MarkAddedToEmbedarr(item.Id); // Reuse the tracking to prevent re-persistence
                _logger.LogInformation("[Mediarow] Successfully persisted {Name} to: {Path}", item.Name, createdPath);

                // Add to the library if configured (series are imported directly with all episodes)
                await _persistenceService.AddToLibraryAsync(createdPath, item.Type, item);
            }
            else
            {
                _logger.LogDebug("[Mediarow] Item {Name} was not persisted (already exists or failed)", item.Name);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Mediarow] Error triggering persistence for {Name}", item.Name);
        }
    }

    /// <summary>
    /// Check for and add new episodes to an already-persisted series.
    /// This ensures ongoing shows stay up-to-date with new episodes.
    /// </summary>
    private async Task TriggerSeriesUpdateAsync(BaseItemDto series)
    {
        try
        {
            // Check if series is already persisted (folder exists)
            var seriesPath = _persistenceService.GetSeriesFolderPath(series);
            if (!Directory.Exists(seriesPath))
            {
                _logger.LogDebug("[Mediarow] Series {Name} not persisted, skipping update check", series.Name);
                return;
            }

            _logger.LogDebug("[Mediarow] Checking for new episodes: {Name}", series.Name);

            var newCount = await _persistenceService.UpdateSeriesAsync(series);

            if (newCount > 0)
            {
                _logger.LogInformation("[Mediarow] Added {Count} new episodes for {Name}", newCount, series.Name);

                // Prefer direct incremental episode import; fall back to full scan only when direct import cannot run.
                var imported = await _persistenceService.ImportNewEpisodesAsync(seriesPath, _itemCache.GetEpisodesForSeries(series.Id));
                if (imported == null)
                {
                    _persistenceService.TriggerLibraryScan();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Mediarow] Error checking for series updates: {Name}", series.Name);
        }
    }

    /// <summary>
    /// Check if a real (already persisted) library item needs updates.
    /// For series: check for new aired episodes.
    /// For movies: check if movie is now released and create .strm if needed.
    /// </summary>
    private async Task CheckPersistedItemForUpdatesAsync(Guid itemId, CancellationToken cancellationToken)
    {
        try
        {
            var realItem = _libraryManager.GetItemById(itemId);
            if (realItem == null)
            {
                return;
            }

            // Handle Series
            if (realItem is Series series)
            {
                await CheckPersistedSeriesForUpdatesAsync(series, cancellationToken);
            }
            // Handle Movies - check if movie folder exists but .strm doesn't (was unreleased, now released)
            else if (realItem is MediaBrowser.Controller.Entities.Movies.Movie movie)
            {
                await CheckPersistedMovieForUpdatesAsync(movie, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Mediarow] Error checking persisted item for updates: {Id}", itemId);
        }
    }

    /// <summary>
    /// Check if a persisted series has new aired episodes to add.
    /// </summary>
    private async Task CheckPersistedSeriesForUpdatesAsync(Series series, CancellationToken cancellationToken)
    {
        try
        {
            // Shares the background sync's per-series lock, delta state and direct import (no full library scan).
            var result = await _episodeSync.SyncSeriesAsync(series, EpisodeSyncTrigger.PageOpen, cancellationToken);
            if (result is { NewEpisodes: > 0 })
            {
                _logger.LogInformation("[Mediarow] Added {Count} new episodes for persisted series: {Name}",
                    result.NewEpisodes, series.Name);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Mediarow] Error checking persisted series for updates: {Name}", series.Name);
        }
    }

    /// <summary>
    /// Check if a movie that was previously unreleased is now released.
    /// </summary>
    private async Task CheckPersistedMovieForUpdatesAsync(MediaBrowser.Controller.Entities.Movies.Movie movie, CancellationToken cancellationToken)
    {
        try
        {
            // Check if movie has a .strm file
            if (movie.Path == null || !movie.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // If the .strm file already exists, nothing to do
            if (File.Exists(movie.Path))
            {
                return;
            }

            // Movie folder exists but no .strm - check if it's now released
            var movieDto = new BaseItemDto
            {
                Id = movie.Id,
                Name = movie.Name,
                Type = BaseItemKind.Movie,
                ProductionYear = movie.ProductionYear,
                ProviderIds = movie.ProviderIds,
                PremiereDate = movie.PremiereDate
            };

            // Try to create the movie now
            var createdPath = await _persistenceService.PersistMovieAsync(movieDto, cancellationToken);
            if (!string.IsNullOrEmpty(createdPath))
            {
                _logger.LogInformation("[Mediarow] Created .strm for now-released movie: {Name}", movie.Name);
                await _persistenceService.AddToLibraryAsync(createdPath, BaseItemKind.Movie, movieDto);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Mediarow] Error checking persisted movie for updates: {Name}", movie.Name);
        }
    }

    /// <summary>
    /// Check if an episode is a persisted anime that needs MediaSources added for version selector.
    /// </summary>
    private bool IsPersistedAnimeEpisode(Episode episode)
    {
        var config = MediarowPlugin.Instance?.Configuration;
        _logger.LogDebug("[Mediarow] IsPersistedAnimeEpisode: Config={HasConfig}, EnableAudioVersions={Enable}, AudioTracks={Tracks}",
            config != null, config?.EnableAnimeAudioVersions, config?.AnimeAudioTracks ?? "null");

        if (config?.EnableAnimeAudioVersions != true || string.IsNullOrEmpty(config.AnimeAudioTracks))
        {
            _logger.LogDebug("[Mediarow] IsPersistedAnimeEpisode: Config check failed, returning false");
            return false;
        }

        // Check if it has a .strm file
        if (string.IsNullOrEmpty(episode.Path) || !episode.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("[Mediarow] IsPersistedAnimeEpisode: Not a .strm file - Path={Path}", episode.Path ?? "null");
            return false;
        }

        // Read .strm to check if it's an anime URL
        try
        {
            if (!File.Exists(episode.Path))
            {
                _logger.LogDebug("[Mediarow] IsPersistedAnimeEpisode: File does not exist - Path={Path}", episode.Path);
                return false;
            }

            var strmContent = File.ReadAllText(episode.Path).Trim();
            _logger.LogDebug("[Mediarow] IsPersistedAnimeEpisode: StrmContent={Content}", strmContent);
            var isAnime = StrmMarker.IsAnime(strmContent);
            _logger.LogDebug("[Mediarow] IsPersistedAnimeEpisode: IsAnimeUrl={IsAnime}", isAnime);
            return isAnime;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Mediarow] Error reading .strm file for anime check: {Path}", episode.Path);
            return false;
        }
    }

    /// <summary>
    /// Add MediaSources to a BaseItemDto for persisted anime episodes.
    /// This allows clients to show the version selector (SUB/DUB) in the player.
    /// </summary>
    private async Task AddAnimeMediaSourcesToDto(BaseItemDto dto, Episode episode, CancellationToken cancellationToken)
    {
        try
        {
            var config = MediarowPlugin.Instance?.Configuration;
            if (config == null)
            {
                return;
            }

            // Read .strm content to get the anime URL
            if (string.IsNullOrEmpty(episode.Path) || !File.Exists(episode.Path))
            {
                return;
            }

            var strmContent = await File.ReadAllTextAsync(episode.Path, cancellationToken);
            strmContent = strmContent.Trim();

            if (!StrmMarker.IsAnime(strmContent))
            {
                return;
            }

            // Parse the URL: mediarow://anime/{anilistId}/{episode}
            var uri = new Uri(strmContent);
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            if (segments.Length < 2)
            {
                _logger.LogWarning("[Mediarow] Invalid anime URL format: {Url}", strmContent);
                return;
            }

            var anilistId = segments[0];
            var episodeNum = segments[1];

            // Fetch runtime from API if not set (critical for player progress tracking)
            var runTimeTicks = await _searchResultFactory.GetRuntimeAsync(episode, cancellationToken);
            if (runTimeTicks.HasValue && episode.RunTimeTicks != runTimeTicks.Value)
            {
                episode.RunTimeTicks = runTimeTicks.Value;
                await _libraryManager.UpdateItemAsync(episode, episode.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken);
                _logger.LogInformation("[Mediarow] Updated database RunTimeTicks for anime {Name} during lookup: {Ticks} ({Minutes} min)",
                    episode.Name, runTimeTicks.Value, runTimeTicks.Value / 600_000_000);
                dto.RunTimeTicks = runTimeTicks.Value;
            }

            var template = config.DirectAnimeUrlTemplate;
            if (string.IsNullOrEmpty(template))
            {
                _logger.LogDebug("[Mediarow] DirectAnimeUrlTemplate not configured for persisted anime");
                return;
            }

            // Parse audio tracks from config
            var audioTracks = config.AnimeAudioTracks
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (audioTracks.Length == 0)
            {
                audioTracks = new[] { "sub", "dub" };
            }

            // Build MediaSource for each audio track
            var mediaSources = audioTracks.Select(track =>
            {
                var streamUrl = template
                    .Replace("{id}", Uri.EscapeDataString(anilistId), StringComparison.OrdinalIgnoreCase)
                    .Replace("{anilist}", Uri.EscapeDataString(anilistId), StringComparison.OrdinalIgnoreCase)
                    .Replace("{episode}", Uri.EscapeDataString(episodeNum), StringComparison.OrdinalIgnoreCase)
                    .Replace("{absolute}", Uri.EscapeDataString(episodeNum), StringComparison.OrdinalIgnoreCase)
                    .Replace("{audio}", Uri.EscapeDataString(track.ToLowerInvariant()), StringComparison.OrdinalIgnoreCase);

                // Generate a stable unique ID for this MediaSource
                var input = $"persisted:{episode.Id:N}:{track.ToLowerInvariant()}";
                using var md5 = System.Security.Cryptography.MD5.Create();
                var hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(input));
                var sourceId = new Guid(hash).ToString("N");

                // Store the mapping so we can resolve this MediaSource ID to the episode later
                _itemCache.StoreMediaSourceMapping(sourceId, episode.Id);

                _logger.LogDebug("[Mediarow] Built MediaSource for persisted anime '{Name}' ({Track}): Id={SourceId}",
                    episode.Name, track, sourceId);

                return new MediaSourceInfo
                {
                    Id = sourceId,
                    Name = track.ToUpperInvariant(),  // "SUB", "DUB" shown in version selector
                    Path = streamUrl,
                    Protocol = MediaProtocol.Http,
                    Type = MediaSourceType.Default,
                    Container = "hls",
                    IsRemote = true,
                    SupportsDirectPlay = true,
                    SupportsDirectStream = false,
                    SupportsTranscoding = false,
                    SupportsProbing = false,
                    RequiresOpening = false,
                    RequiresClosing = false,
                    RunTimeTicks = dto.RunTimeTicks
                };
            }).ToArray();

            dto.MediaSources = mediaSources;

            _logger.LogInformation("[Mediarow] Added {Count} MediaSources to persisted anime episode {Name}: {Sources}",
                mediaSources.Length, episode.Name, string.Join(", ", audioTracks.Select(t => t.ToUpperInvariant())));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Mediarow] Error adding MediaSources to persisted anime: {Name}", episode.Name);
        }
    }

    /// <summary>
    /// Build a BaseItemDto from a library Episode.
    /// Used when returning episode data for a MediaSource ID lookup.
    /// </summary>
    private BaseItemDto BuildBaseItemDtoFromEpisode(Episode episode, Guid? userId = null)
    {
        var dto = new BaseItemDto
        {
            Id = episode.Id,
            Name = episode.Name,
            Type = BaseItemKind.Episode,
            SeriesId = episode.SeriesId,
            ServerId = _serverApplicationHost.SystemId,
            SeriesName = episode.SeriesName,
            SeasonId = episode.SeasonId,
            MediaType = Jellyfin.Data.Enums.MediaType.Video,
            ParentIndexNumber = episode.ParentIndexNumber,
            IndexNumber = episode.IndexNumber,
            Overview = episode.Overview,
            PremiereDate = episode.PremiereDate,
            ProductionYear = episode.ProductionYear,
            RunTimeTicks = episode.RunTimeTicks,
            ProviderIds = episode.ProviderIds,
            Path = episode.Path
        };

        // Add UserData for resume position if userId is provided
        if (userId.HasValue)
        {
            var user = _userManager.GetUserById(userId.Value);
            if (user != null)
            {
                var userData = _userDataManager.GetUserData(user, episode);
                if (userData != null)
                {
                    dto.UserData = new UserItemDataDto
                    {
                        Key = episode.GetUserDataKeys().FirstOrDefault() ?? episode.Id.ToString("N"),
                        PlaybackPositionTicks = userData.PlaybackPositionTicks,
                        PlayCount = userData.PlayCount,
                        IsFavorite = userData.IsFavorite,
                        Played = userData.Played,
                        LastPlayedDate = userData.LastPlayedDate
                    };
                }
            }
        }

        return dto;
    }
}
