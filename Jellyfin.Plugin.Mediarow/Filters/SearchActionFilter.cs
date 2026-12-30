using Jellyfin.Plugin.Mediarow.Extensions;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Filters;

public class SearchActionFilter : IAsyncActionFilter, IOrderedFilter
{
    private static readonly TimeSpan CatalogWaitLimit = TimeSpan.FromSeconds(8);
    private readonly MediarowService _mediarowService;
    private readonly VirtualResumeTracker _virtualResumeTracker;
    private readonly UserPermissionGuard _guard;
    private readonly ILogger<SearchActionFilter> _logger;

    public SearchActionFilter(
        MediarowService mediarowService,
        VirtualResumeTracker virtualResumeTracker,
        UserPermissionGuard guard,
        ILogger<SearchActionFilter> logger)
    {
        _mediarowService = mediarowService;
        _virtualResumeTracker = virtualResumeTracker;
        _guard = guard;
        _logger = logger;
    }

    public int Order => 1;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // Check if plugin is enabled
        if (!_mediarowService.IsEnabled)
        {
            await next();
            return;
        }

        // Check if this is an Items search. /Search/Hints returns a different result type that Mediarow does not merge.
        if (!context.IsApiSearchAction() || context.GetControllerName() == "Search")
        {
            await next();
            return;
        }

        // Check for searchTerm
        if (!context.TryGetActionArgument<string>("searchTerm", out var searchTerm)
            || string.IsNullOrWhiteSpace(searchTerm))
        {
            await next();
            return;
        }

        // Searches scoped to a specific real library (parentId) should not stall on or merge global virtual results.
        if (context.ActionArguments.TryGetValue("parentId", out var parentObj) &&
            parentObj is Guid parentId && parentId != Guid.Empty)
        {
            await next();
            return;
        }

        // Virtual catalog items have no personal library state (favorite, played, resumable).
        if (HasPersonalOnlyFilter(context.ActionArguments))
        {
            await next();
            return;
        }

        // Resolve the target user (honoring userId for administrators) before starting upstream catalog requests
        // or expanding local query pagination.
        Guid requestedUserId = context.ActionArguments.TryGetValue("userId", out var userIdObj) && userIdObj is Guid parsedUserId
            ? parsedUserId
            : Guid.Empty;
        UserAccessResult access = _guard.Resolve(context.HttpContext.User, requestedUserId);
        if (!access.Succeeded)
        {
            await next();
            return;
        }

        UserSessionContext session = access.Context!;

        // Get requested item types and narrow to virtual categories the target user is allowed to browse
        var requestedTypes = context.GetRequestedItemTypes();
        if (!session.Rules.CanBrowseVirtualMovies)
        {
            requestedTypes.Remove(Jellyfin.Data.Enums.BaseItemKind.Movie);
        }
        if (!session.Rules.CanBrowseVirtualSeries && !session.Rules.CanBrowseVirtualAnime)
        {
            requestedTypes.Remove(Jellyfin.Data.Enums.BaseItemKind.Series);
        }
        if (requestedTypes.Count == 0)
        {
            await next();
            return;
        }

        context.TryGetActionArgument("startIndex", out var startIndex, 0);
        var hasLimit = context.TryGetActionArgument("limit", out var limit, 0);
        startIndex = Math.Max(0, startIndex);
        limit = Math.Max(0, limit);

        // Start the catalog request before Jellyfin's local search so the two run concurrently.
        var dynamicSearch = SearchCatalogSafelyAsync(
            searchTerm,
            requestedTypes,
            context.HttpContext.RequestAborted);

        // Jellyfin pages its own results, so request everything through the end of this page and page the merge once.
        // For count-only queries (limit == 0), keep limit = 0 even when startIndex > 0 so Jellyfin does not hydrate
        // discarded items; MediarowService.SearchAsync already deduplicates against the library via provider IDs.
        context.ActionArguments["startIndex"] = 0;
        if (hasLimit)
        {
            context.ActionArguments["limit"] = limit == 0 ? 0 : startIndex + limit;
        }

        var resultContext = await next();

        // Jellyfin returns ObjectResult, not OkObjectResult.
        if (resultContext.Exception is not null ||
            resultContext.Result is not ObjectResult objectResult ||
            objectResult.Value is not QueryResult<BaseItemDto> originalResults)
        {
            ObserveInBackground(dynamicSearch);
            return;
        }

        var dynamicResults = new List<BaseItemDto>();
        try
        {
            dynamicResults = await dynamicSearch
                .WaitAsync(CatalogWaitLimit, context.HttpContext.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ObserveInBackground(dynamicSearch);
            _logger.LogInformation(
                "[Mediarow] Catalog search for '{Query}' exceeded {Seconds}s; returning Jellyfin results while it finishes",
                searchTerm,
                CatalogWaitLimit.TotalSeconds);
        }
        catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        var filteredDynamicResults = new List<BaseItemDto>();
        try
        {
            var unseen = ApplyQueryFilters(
                CatalogDuplicateFilter.ExcludeKnown(dynamicResults, originalResults.Items),
                context.ActionArguments);
            // Re-check target session after awaiting catalog search; project per-user copies so resume data
            // never lands on (or leaks from) shared cached catalog DTOs.
            UserAccessResult currentAccess = _guard.Resolve(context.HttpContext.User, session.UserId);
            if (currentAccess.Succeeded)
            {
                UserSessionContext currentSession = currentAccess.Context!;
                IReadOnlyDictionary<Guid, long> resumeTicks = _virtualResumeTracker.GetResumeTicksForUser(currentSession.UserId);
                filteredDynamicResults = _guard.FilterVisible(currentSession, unseen)
                    .Select(result => VirtualItemProjection.ForUser(
                        result,
                        resumeTicks.TryGetValue(result.Id, out long ticks)
                            ? new UserItemDataDto { Key = result.Id.ToString("N"), PlaybackPositionTicks = ticks }
                            : null))
                    .ToList();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error merging dynamic search results for '{Query}'", searchTerm);
            filteredDynamicResults.Clear();
        }

        var mergedItems = originalResults.Items.Concat(filteredDynamicResults);
        var pagedItems = (hasLimit
                ? mergedItems.Skip(startIndex).Take(limit)
                : mergedItems.Skip(startIndex))
            .ToArray();
        var totalCount = Math.Max(originalResults.TotalRecordCount, originalResults.Items.Count) + filteredDynamicResults.Count;

        _logger.LogInformation(
            "Search for '{Query}' merged {OriginalCount} original + {DynamicCount} dynamic results (total: {Total})",
            searchTerm,
            originalResults.Items.Count,
            filteredDynamicResults.Count,
            totalCount);

        resultContext.Result = new OkObjectResult(new QueryResult<BaseItemDto>
        {
            Items = pagedItems,
            StartIndex = startIndex,
            TotalRecordCount = totalCount
        });
    }

    private static bool HasPersonalOnlyFilter(IDictionary<string, object?> arguments)
    {
        if ((arguments.TryGetValue("isFavorite", out var favObj) && favObj is true) ||
            (arguments.TryGetValue("isPlayed", out var playedObj) && playedObj is true))
        {
            return true;
        }

        if (arguments.TryGetValue("filters", out var filtersObj) && filtersObj is IEnumerable<ItemFilter> filters)
        {
            foreach (var filter in filters)
            {
                if (filter is ItemFilter.IsFavorite or ItemFilter.IsFavoriteOrLikes or ItemFilter.Likes
                    or ItemFilter.IsPlayed or ItemFilter.IsResumable)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IEnumerable<BaseItemDto> ApplyQueryFilters(
        IEnumerable<BaseItemDto> items,
        IDictionary<string, object?> arguments)
    {
        int[] years = arguments.TryGetValue("years", out var yearsObj) && yearsObj is IEnumerable<int> parsedYears
            ? parsedYears.ToArray()
            : Array.Empty<int>();
        string[] genres = arguments.TryGetValue("genres", out var genresObj) && genresObj is IEnumerable<string> parsedGenres
            ? parsedGenres.Where(genre => !string.IsNullOrWhiteSpace(genre)).ToArray()
            : Array.Empty<string>();

        if (years.Length == 0 && genres.Length == 0)
        {
            return items;
        }

        return items.Where(item =>
            (years.Length == 0 || (item.ProductionYear.HasValue && years.Contains(item.ProductionYear.Value))) &&
            (genres.Length == 0 || (item.Genres ?? Array.Empty<string>()).Any(genre => genres.Contains(genre, StringComparer.OrdinalIgnoreCase))));
    }

    private static void ObserveInBackground(Task task)
    {
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task<List<BaseItemDto>> SearchCatalogSafelyAsync(
        string searchTerm,
        HashSet<Jellyfin.Data.Enums.BaseItemKind> requestedTypes,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _mediarowService.SearchAsync(searchTerm, requestedTypes, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new List<BaseItemDto>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error searching dynamic catalog for '{Query}'", searchTerm);
            return new List<BaseItemDto>();
        }
    }
}
