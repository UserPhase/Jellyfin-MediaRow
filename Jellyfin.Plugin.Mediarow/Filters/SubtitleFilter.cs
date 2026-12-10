using Jellyfin.Plugin.Mediarow.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Filters;

/// <summary>
/// Filter that intercepts subtitle requests for dynamic items and serves
/// cached subtitles from OpenSubtitles.
/// </summary>
public class SubtitleFilter : IAsyncActionFilter, IOrderedFilter
{
    private readonly DynamicItemCache _itemCache;
    private readonly SubtitleService _subtitleService;
    private readonly ILogger<SubtitleFilter> _logger;
    private readonly UserPermissionGuard? _guard;

    private static readonly HashSet<string> SubtitleActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "GetSubtitle",
        "GetSubtitleWithTicks"
    };

    public SubtitleFilter(
        DynamicItemCache itemCache,
        SubtitleService subtitleService,
        ILogger<SubtitleFilter> logger,
        UserPermissionGuard? guard = null)
    {
        _itemCache = itemCache;
        _subtitleService = subtitleService;
        _logger = logger;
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

        var controllerName = (context.ActionDescriptor as ControllerActionDescriptor)?.ControllerName;
        var actionName = (context.ActionDescriptor as ControllerActionDescriptor)?.ActionName;

        // Check if this is a subtitle request (controller is "Subtitle" singular)
        if (controllerName != "Subtitle" || actionName == null || !SubtitleActions.Contains(actionName))
        {
            await next();
            return;
        }

        // Get route values
        if (!context.ActionArguments.TryGetValue("routeItemId", out var itemIdObj) || itemIdObj is not Guid itemId)
        {
            // Try alternative parameter name
            if (!context.ActionArguments.TryGetValue("itemId", out itemIdObj) || itemIdObj is not Guid altItemId)
            {
                await next();
                return;
            }
            itemId = altItemId;
        }

        // Check if this is a dynamic item
        var cachedItem = _itemCache.GetItem(itemId);
        if (cachedItem == null)
        {
            await next();
            return;
        }

        if (_guard != null && context.HttpContext.User.Identity?.IsAuthenticated == true)
        {
            var access = _guard.Resolve(context.HttpContext.User);
            if (!access.Succeeded || !_guard.CanView(access.Context!, cachedItem))
            {
                context.Result = new NotFoundResult();
                return;
            }
        }

        // Get subtitle index (try both "routeIndex" and "index" parameter names)
        if (!context.ActionArguments.TryGetValue("routeIndex", out var indexObj) || indexObj is not int subtitleIndex)
        {
            // Try alternative parameter name
            if (!context.ActionArguments.TryGetValue("index", out indexObj) || indexObj is not int altIndex)
            {
                _logger.LogWarning("[Mediarow] SubtitleFilter: Missing subtitle index for item {ItemId}", itemId);
                await next();
                return;
            }
            subtitleIndex = altIndex;
        }

        // Get requested format (vtt, js, etc.)
        var format = "vtt";
        if (context.ActionArguments.TryGetValue("routeFormat", out var formatObj) && formatObj is string requestedFormat)
        {
            format = requestedFormat.ToLowerInvariant();
        }

        _logger.LogDebug("[Mediarow] SubtitleFilter: Intercepting subtitle request for dynamic item {ItemId}, index {Index}, format {Format}",
            itemId, subtitleIndex, format);

        // Get cached subtitles
        var subtitles = _itemCache.GetSubtitles(itemId);
        if (subtitles == null || subtitleIndex < 0 || subtitleIndex >= subtitles.Count)
        {
            _logger.LogWarning("[Mediarow] SubtitleFilter: No subtitle at index {Index} for item {ItemId}", subtitleIndex, itemId);
            context.Result = new NotFoundResult();
            return;
        }

        var subtitle = subtitles[subtitleIndex];

        // Get subtitle content (WebVTT)
        var content = await _subtitleService.GetSubtitleContentAsync(itemId, subtitle.LanguageCode, context.HttpContext.RequestAborted);
        if (string.IsNullOrEmpty(content))
        {
            _logger.LogWarning("[Mediarow] SubtitleFilter: Failed to get content for subtitle {Language}", subtitle.LanguageCode);
            context.Result = new NotFoundResult();
            return;
        }

        _logger.LogDebug("[Mediarow] SubtitleFilter: Serving subtitle {Language} for item {ItemId}, format={Format}, length={Length}",
            subtitle.LanguageCode, itemId, format, content.Length);

        // Return appropriate format based on request
        context.HttpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (format == "js")
        {
            // Convert WebVTT to TrackEvents JSON for custom rendering
            var trackEventsJson = SubtitleConverter.WebVttToTrackEvents(content);
            context.Result = new ContentResult
            {
                Content = trackEventsJson,
                ContentType = "application/json; charset=utf-8",
                StatusCode = 200
            };
        }
        else
        {
            // Return WebVTT content
            context.Result = new ContentResult
            {
                Content = content,
                ContentType = "text/vtt; charset=utf-8",
                StatusCode = 200
            };
        }
    }
}
