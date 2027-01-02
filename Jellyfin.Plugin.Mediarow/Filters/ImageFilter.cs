using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Filters;

/// <summary>
/// Filter that intercepts image requests for dynamic items and proxies
/// the images from TMDB/TVDB.
/// </summary>
public class ImageFilter : IAsyncActionFilter, IOrderedFilter
{
    private readonly DynamicItemCache _itemCache;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ImageFilter> _logger;
    private readonly UserPermissionGuard? _guard;
    private readonly ILibraryManager? _libraryManager;

    public ImageFilter(
        DynamicItemCache itemCache,
        IHttpClientFactory httpClientFactory,
        ILogger<ImageFilter> logger,
        UserPermissionGuard? guard = null,
        ILibraryManager? libraryManager = null)
    {
        _itemCache = itemCache;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _guard = guard;
        _libraryManager = libraryManager;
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

        // Check if this is an image request (Image controller, various Get methods)
        if (controllerName != "Image" && controllerName != "Images")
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

        // Always let Jellyfin serve native library/person entities directly.
        if (_libraryManager?.GetItemById(itemId) != null)
        {
            await next();
            return;
        }

        // Determine which image type is being requested (Primary, Backdrop, Logo, etc.)
        string? imageUrl;
        if (context.ActionArguments.TryGetValue("imageType", out var imageTypeObj) &&
            imageTypeObj is ImageType imageType)
        {
            imageUrl = imageType switch
            {
                ImageType.Backdrop => _itemCache.GetBackdropUrl(itemId) ?? _itemCache.GetImageUrl(itemId),
                ImageType.Logo => _itemCache.GetLogoUrl(itemId),
                _ => _itemCache.GetImageUrl(itemId)
            };
        }
        else
        {
            imageUrl = _itemCache.GetImageUrl(itemId);
        }

        if (string.IsNullOrEmpty(imageUrl))
        {
            // Not a dynamic item with image, let Jellyfin handle it
            await next();
            return;
        }

        if (_guard != null && context.HttpContext.User.Identity?.IsAuthenticated == true &&
            _itemCache.GetItem(itemId) is { } cachedItem)
        {
            var access = _guard.Resolve(context.HttpContext.User);
            if (!access.Succeeded || !_guard.CanView(access.Context!, cachedItem))
            {
                context.Result = new NotFoundResult();
                return;
            }
        }

        if (!OutboundHttpSecurity.TryValidateUri(imageUrl, out var initialUri))
        {
            _logger.LogWarning("[Mediarow] Rejected invalid or blocked image URL for item {Id}", itemId);
            context.Result = new NotFoundResult();
            return;
        }

        _logger.LogDebug("[Mediarow] Proxying {ImageType} image for dynamic item {Id}",
            imageTypeObj ?? "Primary", itemId);

        try
        {
            using var client = _httpClientFactory.CreateClient(OutboundHttpSecurity.ImageClientName);
            client.Timeout = Timeout.InfiniteTimeSpan;
            var (response, _) = await OutboundHttpSecurity.SendWithValidatedRedirectsAsync(
                client,
                initialUri,
                (uri, _) => new HttpRequestMessage(HttpMethod.Get, uri),
                OutboundHttpSecurity.ImageRequestTimeout,
                context.HttpContext.RequestAborted).ConfigureAwait(false);

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("[Mediarow] Failed to fetch image: {Status}", response.StatusCode);
                    await next();
                    return;
                }

                var contentType = response.Content.Headers.ContentType?.MediaType;
                if (!OutboundHttpSecurity.IsAllowedRasterImageContentType(contentType))
                {
                    _logger.LogWarning("[Mediarow] Rejected unsupported image content type '{ContentType}' for item {Id}",
                        contentType ?? "none", itemId);
                    context.Result = new NotFoundResult();
                    return;
                }

                var imageData = await OutboundHttpSecurity.ReadBoundedBytesAsync(
                    response.Content,
                    OutboundHttpSecurity.MaxImageBytes,
                    OutboundHttpSecurity.ImageRequestTimeout,
                    context.HttpContext.RequestAborted).ConfigureAwait(false);

                context.HttpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
                context.HttpContext.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
                context.Result = new FileContentResult(imageData, contentType!);
            }
        }
        catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Mediarow] Error fetching image for item {Id} ({ErrorType})", itemId, ex.GetType().Name);
            context.Result = new NotFoundResult();
        }
    }
}
