using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Extensions;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Filters;

/// <summary>
/// Filter that intercepts season and episode requests for dynamic TV series
/// and returns virtual seasons/episodes from the cache.
/// </summary>
public class SeasonEpisodeFilter : IAsyncActionFilter, IOrderedFilter
{
    private readonly DynamicItemCache _itemCache;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IDtoService _dtoService;
    private readonly PersistenceService _persistenceService;
    private readonly SeriesResumeResolver _seriesResumeResolver;
    private readonly UserPermissionGuard _guard;
    private readonly ILogger<SeasonEpisodeFilter> _logger;
    private readonly PlaybackItemResolver? _playbackResolver;
    private readonly SearchResultFactory? _searchResultFactory;
    private readonly DynamicAioStreamsMediaSourceProvider? _nativeAioProvider;
    private readonly UserPreferenceStore? _preferenceStore;

    public SeasonEpisodeFilter(
        DynamicItemCache itemCache,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IDtoService dtoService,
        PersistenceService persistenceService,
        SeriesResumeResolver seriesResumeResolver,
        UserPermissionGuard guard,
        ILogger<SeasonEpisodeFilter> logger,
        PlaybackItemResolver? playbackResolver = null,
        SearchResultFactory? searchResultFactory = null,
        DynamicAioStreamsMediaSourceProvider? nativeAioProvider = null,
        UserPreferenceStore? preferenceStore = null)
    {
        _guard = guard;
        _itemCache = itemCache;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _dtoService = dtoService;
        _persistenceService = persistenceService;
        _seriesResumeResolver = seriesResumeResolver;
        _logger = logger;
        _playbackResolver = playbackResolver;
        _searchResultFactory = searchResultFactory;
        _nativeAioProvider = nativeAioProvider;
        _preferenceStore = preferenceStore;
    }

    private bool TryGetUser(ActionExecutingContext context, out User user)
    {
        user = null!;
        Guid requestedUserId = context.ActionArguments.TryGetValue("userId", out var value) && value is Guid id
            ? id
            : Guid.Empty;
        UserAccessResult access = _guard.Resolve(context.HttpContext.User, requestedUserId);
        if (!access.Succeeded)
        {
            return false;
        }

        var found = _userManager.GetUserById(access.Context!.UserId);
        if (found is null)
        {
            return false;
        }

        user = found;
        return true;
    }

    /// <summary>
    /// Resolves ownership and current policy before handling a virtual parent. Rejected requests
    /// retain an explicit authentication, authorization or visibility result.
    /// </summary>
    private bool CanViewSeries(ActionExecutingContext context, BaseItemDto seriesItem)
    {
        Guid requestedUserId = context.ActionArguments.TryGetValue("userId", out var value) && value is Guid id
            ? id
            : Guid.Empty;
        UserAccessResult access = _guard.Resolve(context.HttpContext.User, requestedUserId);
        if (!access.Succeeded)
        {
            context.Result = access.Failure == UserAccessFailure.Unauthenticated ? new UnauthorizedResult() : new ForbidResult();
            return false;
        }
        if (!_guard.CanView(access.Context!, PolicyItem(seriesItem)))
        { context.Result = new NotFoundResult(); return false; }
        var native = _libraryManager.GetItemById(seriesItem.Id);
        var user = _userManager.GetUserById(access.Context!.UserId);
        if (native != null && (user == null || !native.IsVisibleStandalone(user)))
        { context.Result = new NotFoundResult(); return false; }
        return true;
    }

    private BaseItemDto[] VisibleChildren(ActionExecutingContext context, BaseItemDto parent, IEnumerable<BaseItemDto> children)
    {
        if (!CanViewSeries(context, parent)) return [];
        Guid requested = context.ActionArguments.TryGetValue("userId", out var value) && value is Guid id ? id : Guid.Empty;
        var access = _guard.Resolve(context.HttpContext.User, requested);
        if (!access.Succeeded) return [];
        var user = _userManager.GetUserById(access.Context!.UserId);
        return _guard.FilterVisible(access.Context!, children.Select(PolicyItem))
            .Where(child => _libraryManager.GetItemById(child.Id) is not { } native || user != null && native.IsVisibleStandalone(user))
            .Select(VirtualItemProjection.WithoutUserData).ToArray();
    }

    private BaseItemDto PolicyItem(BaseItemDto item)
    {
        var copy = VirtualItemProjection.WithoutUserData(item);
        if (copy.Type is BaseItemKind.Season or BaseItemKind.Episode && copy.SeriesId.HasValue &&
            _itemCache.GetItem(copy.SeriesId.Value) is { } series)
        {
            // Like native children, an unrated virtual child inherits its parent's certification.
            // An explicit child rating remains authoritative and is checked separately.
            if (string.IsNullOrWhiteSpace(copy.CustomRating) && string.IsNullOrWhiteSpace(copy.OfficialRating))
                copy.OfficialRating = series.CustomRating ?? series.OfficialRating;
            copy.Tags = (copy.Tags ?? []).Concat(series.Tags ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return copy;
    }

    private void SetChildrenResult(ActionExecutingContext context, BaseItemDto parent, IEnumerable<BaseItemDto> children)
    {
        var visible = VisibleChildren(context, parent, children);
        if (context.Result != null) return;
        int offset = context.ActionArguments.TryGetValue("startIndex", out var start) && start is int index ? Math.Max(0, index) : 0;
        int? limit = context.ActionArguments.TryGetValue("limit", out var size) && size is int count ? Math.Max(0, count) : null;
        var page = visible.Skip(offset);
        context.Result = new OkObjectResult(new QueryResult<BaseItemDto>(offset, visible.Length,
            (limit.HasValue ? page.Take(limit.Value) : page).ToArray()));
    }

    private static OkObjectResult EmptyResult() => new(new QueryResult<BaseItemDto>
    {
        Items = Array.Empty<BaseItemDto>(),
        TotalRecordCount = 0
    });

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

        // Debug logging to see all requests
        if (controllerName == "Items")
        {
            _logger.LogDebug("[Mediarow] SeasonEpisodeFilter: Items controller, Action={Action}, Args={Args}",
                actionName, string.Join(", ", context.ActionArguments.Select(kv => $"{kv.Key}={kv.Value}")));
        }

        // Handle TvShows controller
        if (controllerName == "TvShows" && actionName is "GetSeasons" or "GetEpisodes" or "GetNextUp")
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (actionName == "GetSeasons")
                {
                    await HandleGetSeasons(context, next);
                }
                else if (actionName == "GetEpisodes")
                {
                    await HandleGetEpisodes(context, next);
                }
                else
                {
                    await HandleGetNextUp(context, next);
                }
            }
            finally
            {
                _logger.LogDebug("[Mediarow] SeasonEpisodeFilter {Controller}.{Action} completed in {Elapsed:F2} ms (intercepted={Intercepted})",
                    controllerName, actionName, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, context.Result != null);
            }
            return;
        }

        // Handle Items controller - Android TV uses this endpoint with parentId
        if (controllerName == "Items" && actionName is "GetItems" or "GetItemsByUserIdLegacy")
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                await HandleGetItems(context, next);
            }
            finally
            {
                _logger.LogDebug("[Mediarow] SeasonEpisodeFilter {Controller}.{Action} completed in {Elapsed:F2} ms (intercepted={Intercepted})",
                    controllerName, actionName, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, context.Result != null);
            }
            return;
        }

        await next();
    }

    private async Task HandleGetSeasons(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // Get series ID from action arguments
        if (!context.ActionArguments.TryGetValue("seriesId", out var seriesIdObj) || seriesIdObj is not Guid seriesId)
        {
            await next();
            return;
        }

        // Check if this is a dynamic series
        var seriesItem = _itemCache.GetItem(seriesId);
        if (seriesItem == null || !SearchResultFactory.IsDynamicItem(seriesItem))
        {
            await next();
            return;
        }

        if (!CanViewSeries(context, seriesItem))
        {
            context.Result ??= EmptyResult();
            return;
        }

        var nativeSeries = await TryResolveNativeSeriesAsync(context, seriesItem);
        if (context.Result != null) return;
        if (nativeSeries != null)
        {
            context.ActionArguments["seriesId"] = nativeSeries.Id;
            await next();
            return;
        }

        // Get cached seasons, enriching cold virtual series on demand.
        var seasons = _itemCache.GetSeasonsForSeries(seriesId);
        if (seasons == null || seasons.Count == 0)
        {
            await EnsureSeriesEnrichedAsync(seriesItem, context.HttpContext.RequestAborted);
            seasons = _itemCache.GetSeasonsForSeries(seriesId);
        }
        if (seasons == null || seasons.Count == 0)
        {
            _logger.LogDebug("[Mediarow] No cached seasons for dynamic series {Id}", seriesId);
            // Return empty result rather than letting Jellyfin try to look it up
            context.Result = new OkObjectResult(new QueryResult<BaseItemDto>
            {
                Items = Array.Empty<BaseItemDto>(),
                TotalRecordCount = 0
            });
            return;
        }

        _logger.LogDebug("[Mediarow] Returning {Count} cached seasons for dynamic series {Id}",
            seasons.Count, seriesId);

        SetChildrenResult(context, seriesItem, seasons);
    }

    private async Task HandleGetEpisodes(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // Get series ID from action arguments
        if (!context.ActionArguments.TryGetValue("seriesId", out var seriesIdObj) || seriesIdObj is not Guid seriesId)
        {
            await next();
            return;
        }

        // Check if this is a dynamic series
        var seriesItem = _itemCache.GetItem(seriesId);
        if (seriesItem == null || !SearchResultFactory.IsDynamicItem(seriesItem))
        {
            await next();
            return;
        }

        if (!CanViewSeries(context, seriesItem))
        {
            context.Result ??= EmptyResult();
            return;
        }

        var nativeSeries = await TryResolveNativeSeriesAsync(context, seriesItem);
        if (context.Result != null) return;
        if (nativeSeries != null)
        {
            if (context.ActionArguments.TryGetValue("seasonId", out var virtualSeasonIdObj) &&
                virtualSeasonIdObj is Guid virtualSeasonId &&
                _itemCache.GetItem(virtualSeasonId) is { SeriesId: var sId, IndexNumber: int mappedSeason } &&
                sId == seriesId)
            {
                context.ActionArguments.Remove("seasonId");
                context.ActionArguments["season"] = mappedSeason;
            }
            context.ActionArguments["seriesId"] = nativeSeries.Id;
            await next();
            return;
        }

        // Get season filter - can be seasonId (Guid) or season (int)
        int? seasonNumber = null;

        // First check for seasonId (Guid) - this is what Jellyfin passes when clicking a season
        if (context.ActionArguments.TryGetValue("seasonId", out var seasonIdObj) && seasonIdObj is Guid seasonId)
        {
            // Look up the season to get its number
            var seasonDto = _itemCache.GetItem(seasonId);
            if (seasonDto == null || seasonDto.SeriesId != seriesId || !CanViewSeries(context, seasonDto))
            { context.Result ??= new NotFoundResult(); return; }
            if (seasonDto?.IndexNumber != null)
            {
                seasonNumber = seasonDto.IndexNumber;
            }
        }
        // Also check for season number directly
        else if (context.ActionArguments.TryGetValue("season", out var seasonObj) && seasonObj is int sn)
        {
            seasonNumber = sn;
        }

        // Get cached episodes, enriching cold virtual series on demand.
        List<BaseItemDto>? episodes = seasonNumber.HasValue
            ? _itemCache.GetEpisodesForSeason(seriesId, seasonNumber.Value)
            : _itemCache.GetEpisodesForSeries(seriesId);
        if (episodes == null || episodes.Count == 0)
        {
            await EnsureSeriesEnrichedAsync(seriesItem, context.HttpContext.RequestAborted);
            episodes = seasonNumber.HasValue
                ? _itemCache.GetEpisodesForSeason(seriesId, seasonNumber.Value)
                : _itemCache.GetEpisodesForSeries(seriesId);
        }

        if (episodes == null || episodes.Count == 0)
        {
            _logger.LogDebug("[Mediarow] No cached episodes for dynamic series {Id} (season: {Season})",
                seriesId, seasonNumber?.ToString() ?? "all");
            // Return empty result
            context.Result = new OkObjectResult(new QueryResult<BaseItemDto>
            {
                Items = Array.Empty<BaseItemDto>(),
                TotalRecordCount = 0
            });
            return;
        }

        episodes = VisibleChildren(context, seriesItem, episodes).ToList();
        int total = episodes.Count;
        if (context.Result != null) return;
        // Handle startItemId - Android TV uses this to indicate which episode to start from
        // The client expects the list to start from this item
        if (context.ActionArguments.TryGetValue("startItemId", out var startItemIdObj) && startItemIdObj is Guid startItemId)
        {
            var startIndex = episodes.FindIndex(e => e.Id == startItemId);
            if (startIndex > 0)
            {
                _logger.LogDebug("[Mediarow] Reordering episodes to start from {StartItemId} (index {Index})",
                    startItemId, startIndex);
                // Reorder: put the requested episode first, then the rest
                var reordered = new List<BaseItemDto>();
                reordered.AddRange(episodes.Skip(startIndex));
                reordered.AddRange(episodes.Take(startIndex));
                episodes = reordered;
            }
        }

        int pageOffset = context.ActionArguments.TryGetValue("startIndex", out var offsetObj) && offsetObj is int offset ? Math.Max(0, offset) : 0;
        episodes = episodes.Skip(pageOffset).ToList();
        // Handle limit parameter
        if (context.ActionArguments.TryGetValue("limit", out var limitObj) && limitObj is int limit && limit >= 0)
        {
            episodes = episodes.Take(limit).ToList();
        }

        // Log MediaSources info for first episode
        var firstEp = episodes.FirstOrDefault();
        _logger.LogDebug("[Mediarow] Returning {Count} cached episodes for dynamic series {Id} (season: {Season}). First episode '{Name}' HasMediaSources={HasSources}, Count={SourceCount}",
            episodes.Count, seriesId, seasonNumber?.ToString() ?? "all",
            firstEp?.Name ?? "N/A", firstEp?.MediaSources != null, firstEp?.MediaSources?.Length ?? 0);

        context.Result = new OkObjectResult(new QueryResult<BaseItemDto>
        {
            Items = episodes.ToArray(),
            StartIndex = pageOffset,
            TotalRecordCount = total
        });
    }

    private static bool IsResumableDisabled(ActionExecutingContext context) =>
        context.ActionArguments.TryGetValue("enableResumable", out var value) && value is bool enabled && !enabled;

    private async Task HandleGlobalNextUp(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var executed = await next();
        if (executed.Exception != null ||
            executed.Result is not ObjectResult { Value: QueryResult<BaseItemDto> result } ||
            result.Items.Count == 0 ||
            !TryGetUser(context, out var user))
        {
            return;
        }

        if (_preferenceStore != null)
        {
            var hiddenNextUp = _preferenceStore.Get(user.Id).HiddenNextUpIds;
            if (hiddenNextUp.Count > 0)
            {
                var hiddenSet = hiddenNextUp.ToHashSet();
                var visible = result.Items
                    .Where(item => !hiddenSet.Contains(item.Id) &&
                        !(item.SeriesId is { } seriesId && seriesId != Guid.Empty && hiddenSet.Contains(seriesId)))
                    .ToArray();
                int removed = result.Items.Count - visible.Length;
                if (removed > 0)
                {
                    result.Items = visible;
                    result.TotalRecordCount = Math.Max(visible.Length, result.TotalRecordCount - removed);
                }
            }
        }

        if (result.Items.Count == 0)
        {
            return;
        }

        if (!IsResumableDisabled(context))
        {
            var nextUpSeriesIds = result.Items
                .Where(item => item.SeriesId is { } id && id != Guid.Empty)
                .Select(item => item.SeriesId!.Value)
                .Distinct()
                .ToArray();
            if (nextUpSeriesIds.Length > 0)
            {
                var resumeEpisodes = _seriesResumeResolver.FindResumeEpisodes(user, nextUpSeriesIds);
                if (resumeEpisodes.Count > 0)
                {
                    // Jellyfin only advances Next Up after an episode is finished; show the episode the user is part-way through instead.
                    var dtoOptions = new DtoOptions(true);
                    result.Items = result.Items
                        .Select(item => item.SeriesId is { } id && resumeEpisodes.TryGetValue(id, out var episode) && episode.Id != item.Id && episode.IsVisible(user, false) && episode.IsVisibleStandalone(user)
                            ? _dtoService.GetBaseItemDto(episode, dtoOptions, user)
                            : item)
                        .ToArray();
                }
            }
        }

        if (_libraryManager.GetItemById(result.Items[0].Id) is Episode topGlobalNextUp)
        {
            _nativeAioProvider?.PrefetchEpisodeStreams(topGlobalNextUp);
        }
    }

    private async Task HandleGetNextUp(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // Check if seriesId is provided - this means we're getting next up for a specific series
        if (!context.ActionArguments.TryGetValue("seriesId", out var seriesIdObj) || seriesIdObj is not Guid seriesId)
        {
            await HandleGlobalNextUp(context, next);
            return;
        }

        var seriesItem = _itemCache.GetItem(seriesId);
        var isDynamic = seriesItem != null && SearchResultFactory.IsDynamicItem(seriesItem);
        if (isDynamic && !CanViewSeries(context, seriesItem!)) return;
        BaseItem? librarySeries;
        if (isDynamic)
        {
            librarySeries = await TryResolveNativeSeriesAsync(context, seriesItem!);
            if (context.Result != null) return;
        }
        else
        {
            librarySeries = _libraryManager.GetItemById(seriesId);
        }

        if (librarySeries is Series)
        {
            if (TryGetUser(context, out var user))
            {
                if (!librarySeries.IsVisible(user, false) || !librarySeries.IsVisibleStandalone(user))
                { context.Result = new NotFoundResult(); return; }
                if (!IsResumableDisabled(context))
                {
                    var resumeEpisode = _seriesResumeResolver?.FindResumeEpisode(user, librarySeries);
                    if (resumeEpisode != null && resumeEpisode.IsVisible(user, false) && resumeEpisode.IsVisibleStandalone(user))
                    {
                        _nativeAioProvider?.PrefetchEpisodeStreams(resumeEpisode);
                        _logger.LogDebug("[Mediarow] HandleGetNextUp: Returning in-progress episode {Name} for series {Id}", resumeEpisode.Name, librarySeries.Id);
                        context.Result = new OkObjectResult(new QueryResult<BaseItemDto>
                        {
                            Items = [_dtoService.GetBaseItemDto(resumeEpisode, new DtoOptions(true), user)],
                            TotalRecordCount = 1
                        });
                        return;
                    }
                }
            }

            if (isDynamic)
            {
                // Let Jellyfin compute Next Up from the imported series' watch history.
                context.ActionArguments["seriesId"] = librarySeries.Id;
            }

            var executed = await next();
            if (executed.Exception == null &&
                executed.Result is ObjectResult { Value: QueryResult<BaseItemDto> nextUp } &&
                nextUp.Items is { Count: > 0 } &&
                _libraryManager.GetItemById(nextUp.Items[0].Id) is Episode nextUpEpisode)
            {
                _nativeAioProvider?.PrefetchEpisodeStreams(nextUpEpisode);
            }

            return;
        }

        if (!isDynamic)
        {
            // Not a dynamic series, let Jellyfin handle it
            await next();
            return;
        }

        _logger.LogDebug("[Mediarow] HandleGetNextUp: Intercepting for dynamic series {Id}", seriesId);

        // For dynamic series, return the first episode of season 1 as "next up", enriching cold series on demand.
        var episodes = _itemCache.GetEpisodesForSeason(seriesId, 1);
        if (episodes == null || episodes.Count == 0)
        {
            await EnsureSeriesEnrichedAsync(seriesItem!, context.HttpContext.RequestAborted);
            episodes = _itemCache.GetEpisodesForSeason(seriesId, 1) ?? _itemCache.GetEpisodesForSeries(seriesId);
        }
        if (episodes != null && episodes.Count > 0)
        {
            var firstEpisode = VisibleChildren(context, seriesItem!, episodes)
                .OrderBy(e => e.ParentIndexNumber is null or 0 ? int.MaxValue : e.ParentIndexNumber.Value)
                .ThenBy(e => e.IndexNumber ?? 0)
                .FirstOrDefault();
            if (context.Result != null) return;
            if (firstEpisode == null) { context.Result = EmptyResult(); return; }
            _logger.LogDebug("[Mediarow] HandleGetNextUp: Returning first episode {Name} for dynamic series", firstEpisode.Name);

            context.Result = new OkObjectResult(new QueryResult<BaseItemDto>
            {
                Items = new[] { firstEpisode },
                TotalRecordCount = 1
            });
            return;
        }

        // No episodes available, return empty result
        _logger.LogDebug("[Mediarow] HandleGetNextUp: No episodes found for dynamic series {Id}", seriesId);
        context.Result = new OkObjectResult(new QueryResult<BaseItemDto>
        {
            Items = Array.Empty<BaseItemDto>(),
            TotalRecordCount = 0
        });
    }

    private async Task HandleGetItems(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // Check for parentId parameter - Android TV uses this to get children of items
        // parentId can be Guid or Guid? (nullable) - when boxed, Guid? becomes Guid or null
        if (!context.ActionArguments.TryGetValue("parentId", out var parentIdObj) ||
            parentIdObj == null ||
            parentIdObj is not Guid parentId)
        {
            await next();
            return;
        }

        _logger.LogDebug("[Mediarow] HandleGetItems: Checking parentId {ParentId}", parentId);

        // Check if parent is a dynamic item
        var parentItem = _itemCache.GetItem(parentId);
        if (parentItem == null || !SearchResultFactory.IsDynamicItem(parentItem))
        {
            await next();
            return;
        }
        if (!CanViewSeries(context, parentItem)) return;
        if (parentItem.Type == BaseItemKind.Season)
        {
            var series = parentItem.SeriesId.HasValue ? _itemCache.GetItem(parentItem.SeriesId.Value) : null;
            if (series == null || !CanViewSeries(context, series))
            { context.Result ??= new NotFoundResult(); return; }
        }

        // If parent is a series, redirect to native series or return seasons/episodes
        if (parentItem.Type == BaseItemKind.Series)
        {
            var nativeSeries = await TryResolveNativeSeriesAsync(context, parentItem);
            if (context.Result != null) return;
            if (nativeSeries != null)
            {
                context.ActionArguments["parentId"] = nativeSeries.Id;
                await next();
                return;
            }

            var includeTypes = context.ActionArguments.TryGetValue("includeItemTypes", out var includeObj) && includeObj is BaseItemKind[] types
                ? types
                : Array.Empty<BaseItemKind>();
            bool wantsEpisodesOnly = includeTypes.Contains(BaseItemKind.Episode) && !includeTypes.Contains(BaseItemKind.Season);

            var seasons = _itemCache.GetSeasonsForSeries(parentId);
            if (seasons == null || seasons.Count == 0)
            {
                await EnsureSeriesEnrichedAsync(parentItem, context.HttpContext.RequestAborted);
                seasons = _itemCache.GetSeasonsForSeries(parentId);
            }

            if (wantsEpisodesOnly)
            {
                var allEpisodes = _itemCache.GetEpisodesForSeries(parentId);
                if (allEpisodes != null && allEpisodes.Count > 0)
                {
                    SetChildrenResult(context, parentItem, allEpisodes);
                    return;
                }
            }

            if (seasons != null && seasons.Count > 0)
            {
                _logger.LogDebug("[Mediarow] Items/GetItems: Returning {Count} seasons for dynamic series {Id}",
                    seasons.Count, parentId);

                SetChildrenResult(context, parentItem, seasons);
                return;
            }
        }

        // If parent is a season, redirect to native season or return cached/enriched virtual episodes
        if (parentItem.Type == BaseItemKind.Season)
        {
            // Get the series ID and season number
            var seriesId = parentItem.SeriesId ?? Guid.Empty;
            var seasonNumber = parentItem.IndexNumber;

            if (seriesId != Guid.Empty && seasonNumber.HasValue)
            {
                var seriesItem = _itemCache.GetItem(seriesId);
                if (seriesItem != null)
                {
                    var nativeSeries = await TryResolveNativeSeriesAsync(context, seriesItem);
                    if (context.Result != null) return;
                    if (nativeSeries != null)
                    {
                        var nativeSeason = _libraryManager.GetItemsResult(new InternalItemsQuery
                            {
                                ParentId = nativeSeries.Id,
                                IncludeItemTypes = [BaseItemKind.Season]
                            }).Items
                            .FirstOrDefault(season => season.IndexNumber == seasonNumber.Value);
                        if (nativeSeason != null)
                        {
                            if (TryGetUser(context, out var user) &&
                                (!nativeSeason.IsVisible(user, false) || !nativeSeason.IsVisibleStandalone(user)))
                            {
                                context.Result = new NotFoundResult();
                                return;
                            }

                            context.ActionArguments["parentId"] = nativeSeason.Id;
                            await next();
                            return;
                        }
                    }
                }

                var episodes = _itemCache.GetEpisodesForSeason(seriesId, seasonNumber.Value);
                if ((episodes == null || episodes.Count == 0) && seriesItem != null)
                {
                    await EnsureSeriesEnrichedAsync(seriesItem, context.HttpContext.RequestAborted);
                    episodes = _itemCache.GetEpisodesForSeason(seriesId, seasonNumber.Value);
                }

                if (episodes != null && episodes.Count > 0)
                {
                    _logger.LogDebug("[Mediarow] Items/GetItems: Returning {Count} episodes for dynamic season {SeasonNum} of series {SeriesId}",
                        episodes.Count, seasonNumber.Value, seriesId);

                    SetChildrenResult(context, parentItem, episodes);
                    return;
                }
            }
        }

        // Return empty result for dynamic items with no children
        _logger.LogDebug("[Mediarow] Items/GetItems: No children found for dynamic item {Id}", parentId);
        context.Result = new OkObjectResult(new QueryResult<BaseItemDto>
        {
            Items = Array.Empty<BaseItemDto>(),
            TotalRecordCount = 0
        });
    }

    private async Task<BaseItem?> TryResolveNativeSeriesAsync(ActionExecutingContext context, BaseItemDto seriesItem)
    {
        var config = MediarowPlugin.Instance?.Configuration;
        var shouldMaterialize = config?.StreamProvider == StreamProvider.AIOStreams &&
            config.EnablePersistence &&
            _playbackResolver != null;

        var existing = _persistenceService.FindExistingLibraryItem(seriesItem);
        if (existing is Series)
        {
            if (TryGetUser(context, out var user) &&
                (!existing.IsVisible(user, false) || !existing.IsVisibleStandalone(user)))
            {
                context.Result = new NotFoundResult();
                return null;
            }

            if (!shouldMaterialize)
            {
                return existing;
            }
        }

        if (!shouldMaterialize)
        {
            return null;
        }

        try
        {
            var resolved = await _playbackResolver!.ResolveAsync(
                seriesItem,
                context.HttpContext.RequestAborted,
                knownExisting: existing,
                existingChecked: true);
            if (resolved == null)
            {
                context.Result = new ObjectResult(new { Error = "The title is waiting for the Jellyfin library scan. Retry shortly." }) { StatusCode = 409 };
                return null;
            }

            if (TryGetUser(context, out var user) &&
                (!resolved.IsVisible(user, false) || !resolved.IsVisibleStandalone(user)))
            {
                context.Result = new NotFoundResult();
                return null;
            }

            return resolved;
        }
        catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            _logger.LogWarning("[Mediarow] Cannot prepare series {Id} ({ErrorType})", seriesItem.Id, ex.GetType().Name);
            context.Result = new ObjectResult(new { Error = "The title could not be prepared. Check persistence, library folders, and metadata settings." }) { StatusCode = 502 };
            return null;
        }
    }

    private async Task EnsureSeriesEnrichedAsync(BaseItemDto seriesItem, CancellationToken cancellationToken)
    {
        if (_searchResultFactory == null || _itemCache.GetEpisodesForSeries(seriesItem.Id) is { Count: > 0 })
        {
            return;
        }

        try
        {
            await _searchResultFactory.EnrichSeriesDtoAsync(seriesItem, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            _logger.LogWarning("[Mediarow] Could not enrich cold virtual series {Id} ({ErrorType})", seriesItem.Id, ex.GetType().Name);
        }
    }
}
