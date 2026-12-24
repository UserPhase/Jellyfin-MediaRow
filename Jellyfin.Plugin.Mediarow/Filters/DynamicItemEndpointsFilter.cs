using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Filters;

/// <summary>
/// Filter that intercepts secondary item endpoints (Similar, ThemeMedia, etc.)
/// for dynamic items and returns appropriate empty responses instead of 404s.
/// </summary>
public class DynamicItemEndpointsFilter : IAsyncActionFilter, IOrderedFilter
{
    private readonly DynamicItemCache _itemCache;
    private readonly ILogger<DynamicItemEndpointsFilter> _logger;
    private readonly VirtualResumeTracker? _virtualResumeTracker;
    private readonly UserPermissionGuard? _guard;

    // Endpoints that we should intercept for dynamic items
    private static readonly HashSet<string> InterceptedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "GetSimilarItems",
        "GetThemeMedia",
        "GetThemeSongs",
        "GetThemeVideos",
        "GetSpecialFeatures",
        "GetLocalTrailers",
        "GetIntros",
    };

    public DynamicItemEndpointsFilter(
        DynamicItemCache itemCache,
        ILogger<DynamicItemEndpointsFilter> logger,
        VirtualResumeTracker? virtualResumeTracker = null,
        UserPermissionGuard? guard = null)
    {
        _itemCache = itemCache;
        _logger = logger;
        _virtualResumeTracker = virtualResumeTracker;
        _guard = guard;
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

        // Check if this is an action we should intercept
        if (actionName == null || !InterceptedActions.Contains(actionName))
        {
            await next();
            return;
        }

        // Try to get the item ID from the action arguments
        if (!context.ActionArguments.TryGetValue("itemId", out var itemIdObj) || itemIdObj is not Guid itemId)
        {
            await next();
            return;
        }

        // Check if this is a dynamic item in our cache (or user-scoped resume snapshot after cache expiry/restart)
        var cachedItem = _itemCache.GetItem(itemId);
        if (cachedItem == null && _virtualResumeTracker != null)
        {
            Guid requestedUserId = context.ActionArguments.TryGetValue("userId", out var userIdObj) && userIdObj is Guid parsedUser
                ? parsedUser
                : Guid.Empty;
            if (_guard != null)
            {
                var access = _guard.Resolve(context.HttpContext.User, requestedUserId);
                if (access.Succeeded)
                {
                    var tracked = _virtualResumeTracker.GetTrackedItem(access.Context!.UserId, itemId);
                    if (tracked != null && SearchResultFactory.IsDynamicItem(tracked) && _guard.CanView(access.Context!, tracked))
                    {
                        cachedItem = tracked;
                    }
                }
            }
            else if (requestedUserId != Guid.Empty)
            {
                cachedItem = _virtualResumeTracker.GetTrackedItem(requestedUserId, itemId);
            }
        }

        if (cachedItem == null)
        {
            await next();
            return;
        }

        // Verify this is actually a dynamic item by checking for our provider ID
        if (!SearchResultFactory.IsDynamicItem(cachedItem))
        {
            await next();
            return;
        }

        _logger.LogDebug("[Mediarow] Intercepting {Action} for dynamic item {Id}", actionName, itemId);

        // Return appropriate empty response based on the action
        context.Result = actionName switch
        {
            "GetSimilarItems" or "GetIntros" => new OkObjectResult(new QueryResult<BaseItemDto>
            {
                Items = Array.Empty<BaseItemDto>(),
                TotalRecordCount = 0
            }),
            "GetThemeMedia" => new OkObjectResult(new AllThemeMediaResult
            {
                ThemeVideosResult = new ThemeMediaResult { Items = Array.Empty<BaseItemDto>() },
                ThemeSongsResult = new ThemeMediaResult { Items = Array.Empty<BaseItemDto>() },
                SoundtrackSongsResult = new ThemeMediaResult { Items = Array.Empty<BaseItemDto>() }
            }),
            "GetThemeSongs" or "GetThemeVideos" => new OkObjectResult(new ThemeMediaResult
            {
                Items = Array.Empty<BaseItemDto>()
            }),
            "GetSpecialFeatures" or "GetLocalTrailers" => new OkObjectResult(Array.Empty<BaseItemDto>()),
            _ => new OkObjectResult(new { })
        };
    }
}
