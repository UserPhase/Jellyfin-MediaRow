using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Mediarow.Filters;

/// <summary>
/// Filters per-user hidden Continue Watching and Next Up items from Jellyfin's native home endpoints
/// (Resume, NextUp) and the Home Screen Sections plugin's section-content endpoint.
/// </summary>
public sealed class HomeRowVisibilityFilter(
    UserPreferenceStore preferenceStore,
    UserPermissionGuard guard) : IAsyncActionFilter, IOrderedFilter
{
    public int Order => 2;

    private enum HomeSurface
    {
        None,
        ContinueWatching,
        NextUp,
        MixedContinueWatchingAndNextUp
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (MediarowPlugin.Instance?.Configuration is { Enabled: false })
        {
            await next().ConfigureAwait(false);
            return;
        }

        HomeSurface surface = ResolveSurface(context);
        if (surface == HomeSurface.None)
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Prevent browsers and reverse proxies from caching Continue Watching / Next Up responses
        // so removing an item takes effect immediately on refresh instead of waiting for cache expiry.
        if (context.HttpContext.Response != null)
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.HttpContext.Response.Headers.Pragma = "no-cache";
        }

        Guid requestedUserId = context.ActionArguments.TryGetValue("userId", out object? userArg) && userArg is Guid parsedUserId
            ? parsedUserId
            : Guid.Empty;
        UserAccessResult access = guard.Resolve(context.HttpContext.User, requestedUserId);
        if (!access.Succeeded)
        {
            await next().ConfigureAwait(false);
            return;
        }

        UserHomePreferences prefs = preferenceStore.Get(access.Context!.UserId);
        bool hasCw = prefs.HiddenContinueWatchingIds is { Count: > 0 };
        bool hasNextUp = prefs.HiddenNextUpIds is { Count: > 0 };
        bool shouldFilter = surface switch
        {
            HomeSurface.ContinueWatching => hasCw,
            HomeSurface.NextUp => hasNextUp,
            HomeSurface.MixedContinueWatchingAndNextUp => hasCw || hasNextUp,
            _ => false
        };

        if (!shouldFilter)
        {
            await next().ConfigureAwait(false);
            return;
        }

        ActionExecutedContext executed = await next().ConfigureAwait(false);
        if (executed.Exception is not null && !executed.ExceptionHandled)
        {
            return;
        }

        if (executed.Result is not ObjectResult objectResult ||
            objectResult.Value is not QueryResult<BaseItemDto> qr ||
            qr.Items is null || qr.Items.Count == 0)
        {
            return;
        }

        HashSet<Guid>? hiddenCw = hasCw ? prefs.HiddenContinueWatchingIds.ToHashSet() : null;
        HashSet<Guid>? hiddenNextUp = hasNextUp ? prefs.HiddenNextUpIds.ToHashSet() : null;

        var kept = new List<BaseItemDto>(qr.Items.Count);
        int dropped = 0;
        foreach (BaseItemDto item in qr.Items)
        {
            if (IsHidden(item, surface, hiddenCw, hiddenNextUp))
            {
                dropped++;
                continue;
            }

            kept.Add(item);
        }

        if (dropped > 0)
        {
            objectResult.Value = new QueryResult<BaseItemDto>(
                qr.StartIndex,
                Math.Max(0, qr.TotalRecordCount - dropped),
                kept);
        }
    }

    private static HomeSurface ResolveSurface(ActionExecutingContext context)
    {
        ControllerActionDescriptor? descriptor = context.ActionDescriptor as ControllerActionDescriptor;
        string? controller = descriptor?.ControllerName;
        string? action = descriptor?.ActionName;

        if (string.IsNullOrEmpty(controller) && context.RouteData?.Values is { } rv)
        {
            rv.TryGetValue("controller", out object? rawC);
            rv.TryGetValue("action", out object? rawA);
            controller = rawC as string;
            action = rawA as string;
        }

        if (string.Equals(controller, "Items", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(action, "GetResumeItems", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(action, "GetResumeItemsLegacy", StringComparison.OrdinalIgnoreCase)))
        {
            return HomeSurface.ContinueWatching;
        }

        if (string.Equals(controller, "Items", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(action, "GetItems", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(action, "GetItemsByUserIdLegacy", StringComparison.OrdinalIgnoreCase)) &&
            IsResumableOnlyQuery(context))
        {
            return HomeSurface.ContinueWatching;
        }

        if (string.Equals(controller, "TvShows", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(action, "GetNextUp", StringComparison.OrdinalIgnoreCase))
        {
            // Only filter the global Home Next Up row; single-series Next Up (Series detail / Play button) stays unfiltered.
            if (context.ActionArguments.TryGetValue("seriesId", out object? seriesObj) &&
                seriesObj is Guid seriesId && seriesId != Guid.Empty)
            {
                return HomeSurface.None;
            }

            return HomeSurface.NextUp;
        }

        if (string.Equals(controller, "HomeScreen", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(action, "GetSectionContent", StringComparison.OrdinalIgnoreCase))
        {
            string? sectionType = null;
            if (context.RouteData?.Values is { } routeValues &&
                routeValues.TryGetValue("sectionType", out object? rawSection))
            {
                sectionType = rawSection as string;
            }
            else if (context.ActionArguments.TryGetValue("sectionType", out object? argSection))
            {
                sectionType = argSection as string;
            }

            if (string.Equals(sectionType, "ContinueWatching", StringComparison.OrdinalIgnoreCase))
            {
                return HomeSurface.ContinueWatching;
            }

            if (string.Equals(sectionType, "NextUp", StringComparison.OrdinalIgnoreCase))
            {
                return HomeSurface.NextUp;
            }

            if (string.Equals(sectionType, "ContinueWatchingNextUp", StringComparison.OrdinalIgnoreCase))
            {
                return HomeSurface.MixedContinueWatchingAndNextUp;
            }
        }

        return HomeSurface.None;
    }

    private static bool IsResumableOnlyQuery(ActionExecutingContext context)
    {
        if (context.ActionArguments.TryGetValue("searchTerm", out object? searchObj) &&
            searchObj is string search && !string.IsNullOrWhiteSpace(search))
        {
            return false;
        }

        if (context.ActionArguments.TryGetValue("ids", out object? idsObj) &&
            idsObj is IEnumerable<Guid> ids && ids.Any())
        {
            return false;
        }

        if (context.ActionArguments.TryGetValue("filters", out object? filtersObj) &&
            filtersObj is IEnumerable<ItemFilter> filters)
        {
            return filters.Contains(ItemFilter.IsResumable);
        }

        var query = context.HttpContext?.Request?.Query;
        if (query != null && query.TryGetValue("filters", out var rawFilters))
        {
            return rawFilters.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(value => string.Equals(value, "IsResumable", StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private static bool IsHidden(
        BaseItemDto item,
        HomeSurface surface,
        HashSet<Guid>? hiddenCw,
        HashSet<Guid>? hiddenNextUp)
    {
        HomeSurface effectiveSurface = surface == HomeSurface.MixedContinueWatchingAndNextUp
            ? ((item.UserData?.PlaybackPositionTicks ?? 0) > 0 ? HomeSurface.ContinueWatching : HomeSurface.NextUp)
            : surface;

        if (effectiveSurface == HomeSurface.ContinueWatching)
        {
            return hiddenCw != null && hiddenCw.Contains(item.Id);
        }

        if (effectiveSurface == HomeSurface.NextUp)
        {
            return hiddenNextUp != null &&
                (hiddenNextUp.Contains(item.Id) ||
                 (item.SeriesId is { } seriesId && seriesId != Guid.Empty && hiddenNextUp.Contains(seriesId)));
        }

        return false;
    }
}
