using Jellyfin.Plugin.Mediarow.Extensions;
using Jellyfin.Plugin.Mediarow.Services;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Filters;

/// <summary>
/// Stores per-user positions reported by Jellyfin for virtual Mediarow items.
/// </summary>
public sealed class VirtualPlaybackProgressFilter : IAsyncActionFilter, IOrderedFilter
{
    private readonly DynamicItemCache _itemCache;
    private readonly VirtualResumeTracker _resumeTracker;
    private readonly ILogger<VirtualPlaybackProgressFilter> _logger;
    private readonly UserPermissionGuard? _guard;
    private readonly ILibraryManager? _library;
    private readonly IUserManager? _users;
    private readonly IUserDataManager? _userData;
    private readonly IServerConfigurationManager? _configuration;
    private readonly UserPreferenceStore? _preferenceStore;

    public VirtualPlaybackProgressFilter(
        DynamicItemCache itemCache,
        VirtualResumeTracker resumeTracker,
        ILogger<VirtualPlaybackProgressFilter> logger,
        UserPermissionGuard? guard = null, ILibraryManager? library = null, IUserManager? users = null,
        IUserDataManager? userData = null, IServerConfigurationManager? configuration = null,
        UserPreferenceStore? preferenceStore = null)
    {
        _itemCache = itemCache;
        _resumeTracker = resumeTracker;
        _logger = logger;
        _guard = guard; _library = library; _users = users; _userData = userData; _configuration = configuration;
        _preferenceStore = preferenceStore;
    }

    public int Order => 1;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (MediarowPlugin.Instance?.Configuration is { Enabled: false })
        {
            await next();
            return;
        }

        ControllerActionDescriptor? descriptor = context.ActionDescriptor as ControllerActionDescriptor;
        var isPlaybackStart = descriptor?.ControllerName == "Playstate" &&
            descriptor.ActionName is "ReportPlaybackStart" or "OnPlaybackStart";
        var isPlaybackReport = descriptor?.ControllerName == "Playstate" &&
            descriptor.ActionName is "ReportPlaybackProgress" or "ReportPlaybackStopped" or "OnPlaybackProgress" or "OnPlaybackStopped";
        var resetsResume = descriptor?.ControllerName == "Playstate" && descriptor.ActionName is
            "MarkPlayedItem" or "MarkPlayedItemLegacy" or "MarkUnplayedItem" or "MarkUnplayedItemLegacy";
        var updatesUserData = descriptor?.ControllerName == "Items" && descriptor.ActionName is "UpdateItemUserData" or "UpdateItemUserDataLegacy";
        if (!isPlaybackStart && !isPlaybackReport && !resetsResume && !updatesUserData)
        {
            await next();
            return;
        }

        var executed = await next();
        if (executed.Exception != null || context.HttpContext.Response.StatusCode >= 400 ||
            executed.Result is IStatusCodeActionResult { StatusCode: >= 400 } ||
            executed.Result is ForbidResult or ChallengeResult) return;

        if (context.HttpContext.User.Identity?.IsAuthenticated != true || !context.HttpContext.TryGetUserId(out Guid userId))
        {
            _logger.LogDebug("[Mediarow] Ignored virtual playback report because no user ID was available");
            return;
        }
        Guid requested = context.ActionArguments.TryGetValue("userId", out var supplied) && supplied is Guid target ? target : Guid.Empty;
        if (_guard != null)
        {
            var access = _guard.Resolve(context.HttpContext.User, requested);
            if (!access.Succeeded) return;
            userId = access.Context!.UserId;
        }
        else if (requested != Guid.Empty && requested != userId) return;

        if (isPlaybackStart)
        {
            Guid startItemId = context.ActionArguments.Values.OfType<PlaybackProgressInfo>().FirstOrDefault()?.ItemId
                ?? (context.ActionArguments.TryGetValue("itemId", out var startArg) && startArg is Guid parsedStartId ? parsedStartId : Guid.Empty);
            if (startItemId != Guid.Empty)
            {
                var startedNative = _library?.GetItemById(startItemId);
                if (_resumeTracker.HasActiveDismissals(userId))
                {
                    var startedIdentity = startedNative == null ? _itemCache.GetItem(startItemId) : BuildNativeIdentity(startedNative, _library);
                    _resumeTracker.ClearDismissal(userId, startItemId, startedIdentity);
                }

                if (_preferenceStore != null)
                {
                    var unhideIds = new List<Guid> { startItemId };
                    Guid startedSeriesId = Guid.Empty;
                    if (startedNative is Episode startedEpisode && startedEpisode.SeriesId != Guid.Empty)
                    {
                        startedSeriesId = startedEpisode.SeriesId;
                        unhideIds.Add(startedSeriesId);
                    }
                    else if (startedNative == null && _itemCache.GetItem(startItemId)?.SeriesId is Guid cachedSeriesId && cachedSeriesId != Guid.Empty)
                    {
                        startedSeriesId = cachedSeriesId;
                        unhideIds.Add(startedSeriesId);
                    }

                    if (startedSeriesId != Guid.Empty && _library != null)
                    {
                        var hiddenNextUp = _preferenceStore.Get(userId).HiddenNextUpIds;
                        if (hiddenNextUp != null && hiddenNextUp.Count > 0)
                        {
                            foreach (Guid hiddenId in hiddenNextUp)
                            {
                                if (_library.GetItemById(hiddenId) is Episode hiddenEpisode &&
                                    hiddenEpisode.SeriesId == startedSeriesId)
                                {
                                    unhideIds.Add(hiddenId);
                                }
                            }
                        }
                    }

                    _preferenceStore.UnhideContinueWatching(userId, unhideIds);
                    _preferenceStore.UnhideNextUp(userId, unhideIds);
                }
            }
            return;
        }

        if (resetsResume || updatesUserData)
        {
            if (context.ActionArguments.TryGetValue("itemId", out var value) && value is Guid id &&
                (resetsResume || executed.Result is ObjectResult { Value: UserItemDataDto { PlaybackPositionTicks: 0 } }))
                ClearEquivalentItems(userId, id);
            return;
        }

        bool isStop = false;
        Guid itemId;
        long? positionTicks;
        if (context.ActionArguments.Values.OfType<PlaybackProgressInfo>().FirstOrDefault() is { } progress)
        {
            itemId = progress.ItemId;
            positionTicks = progress.PositionTicks;
        }
        else if (context.ActionArguments.Values.OfType<PlaybackStopInfo>().FirstOrDefault() is { } stop)
        {
            isStop = true;
            itemId = stop.ItemId;
            positionTicks = stop.PositionTicks;
        }
        else
        {
            return;
        }

        long ticks = positionTicks.GetValueOrDefault();
        if (itemId == Guid.Empty || !positionTicks.HasValue || ticks < 0)
        {
            return;
        }

        var cached = _itemCache.GetItem(itemId);
        var isDynamicCached = cached != null && SearchResultFactory.IsDynamicItem(cached);
        bool hasActiveDismissals = _resumeTracker.HasActiveDismissals(userId);
        if (!isDynamicCached && !_resumeTracker.HasTrackedItems(userId) && !hasActiveDismissals)
        {
            return;
        }

        var tracked = _resumeTracker.GetTrackedItem(userId, itemId);
        var item = isDynamicCached ? cached : tracked;
        var native = _library?.GetItemById(itemId);
        var identity = native == null ? item : BuildNativeIdentity(native, _library);
        var matchingIds = identity == null ? Array.Empty<Guid>() : _resumeTracker.GetMatchingItemIds(userId, identity).ToArray();
        item ??= matchingIds.Select(id => _resumeTracker.GetTrackedItem(userId, id)).FirstOrDefault(snapshot => snapshot != null);
        if (hasActiveDismissals && _resumeTracker.IsRecentlyDismissed(userId, itemId, identity))
        {
            if (matchingIds.Length > 0 || _resumeTracker.GetResumeTicks(userId, itemId) > 0)
            {
                _resumeTracker.RemoveResumeItems(userId, matchingIds.Append(itemId));
            }

            if (native != null && _userData != null && _users?.GetUserById(userId) is { } dismissedUser &&
                (_guard == null || (_guard.Resolve(context.HttpContext.User, userId) is { Succeeded: true, Context: { } dismissedSession } &&
                    _guard.CanView(dismissedSession, identity!))))
            {
                var nativeState = _userData.GetUserData(dismissedUser, native);
                if (nativeState is { PlaybackPositionTicks: > 0 })
                {
                    nativeState.PlaybackPositionTicks = 0;
                    _userData.SaveUserData(dismissedUser, native, nativeState, UserDataSaveReason.UpdateUserData, context.HttpContext.RequestAborted);
                }
            }

            _logger.LogDebug("[Mediarow] Suppressed trailing playback report for recently dismissed item {ItemId}, user {UserId}", itemId, userId);
            return;
        }

        // Native Jellyfin already owns other titles' history; do not duplicate every playback report.
        if (item == null && matchingIds.Length == 0 && _resumeTracker.GetResumeTicks(userId, itemId) <= 0) return;
        if (_guard != null && identity != null)
        {
            var access = _guard.Resolve(context.HttpContext.User, userId);
            if (!access.Succeeded || !_guard.CanView(access.Context!, identity)) return;
        }
        var user = _users?.GetUserById(userId);
        var state = native == null || user == null ? null : _userData?.GetUserData(user, native);
        long runtime = native?.RunTimeTicks ?? item?.RunTimeTicks ?? 0;
        double completion = Math.Clamp(_configuration?.Configuration.MaxResumePct ?? 90, 1, 100);
        bool failed = isStop && context.ActionArguments.Values.OfType<PlaybackStopInfo>().FirstOrDefault()?.Failed == true;
        if (failed) return;
        if (ticks == 0 || state is { Played: true, PlaybackPositionTicks: 0 } ||
            runtime > 0 && (ticks >= runtime || (decimal)ticks / runtime * 100 > (decimal)completion))
        {
            _resumeTracker.RemoveResumeItems(userId, matchingIds.Append(itemId));
            return;
        }
        if (matchingIds.Length > 0)
        {
            // Retain the existing snapshot identity but keep its position current after import.
            _resumeTracker.UpdateResumeItems(userId, matchingIds, ticks, flushImmediately: isStop);
        }
        else if (item != null)
        {
            _resumeTracker.SaveResumeItem(userId, item, ticks, flushImmediately: isStop);
        }
        else
        {
            _resumeTracker.SaveResumeTicks(userId, itemId, ticks, flushImmediately: isStop);
        }
        _logger.LogDebug("[Mediarow] Saved virtual resume position for item {ItemId}, user {UserId}, ticks {Ticks}, Cached {Cached}",
            itemId, userId, ticks, _itemCache.HasItem(itemId));
    }

    private void ClearEquivalentItems(Guid userId, Guid itemId)
    {
        var native = _library?.GetItemById(itemId);
        var identity = native == null ? _itemCache.GetItem(itemId) ?? _resumeTracker.GetTrackedItem(userId, itemId) : BuildNativeIdentity(native, _library);
        var related = identity == null ? Array.Empty<Guid>() : _resumeTracker.GetMatchingItemIds(userId, identity).ToArray();
        _resumeTracker.RemoveResumeItems(userId, related.Append(itemId));
    }

    internal static BaseItemDto BuildNativeIdentity(BaseItem item, ILibraryManager? library)
    {
        var identity = new BaseItemDto
        {
            Id = item.Id,
            Type = item switch
            {
                Episode => BaseItemKind.Episode, Movie => BaseItemKind.Movie,
                Series => BaseItemKind.Series, Season => BaseItemKind.Season,
                _ => item.GetBaseItemKind()
            },
            ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase),
            RunTimeTicks = item.RunTimeTicks
        };
        if (item is Episode episode)
        {
            identity.SeriesId = episode.SeriesId;
            identity.ParentIndexNumber = episode.ParentIndexNumber;
            identity.IndexNumber = episode.IndexNumber;
            if (episode.SeriesId != Guid.Empty && library?.GetItemById(episode.SeriesId) is Series series)
            {
                foreach (string provider in new[] { "Imdb", "Tmdb", "Tvdb", "AniList" })
                    if (series.ProviderIds.TryGetValue(provider, out string? value) && !string.IsNullOrWhiteSpace(value))
                        identity.ProviderIds["Series" + provider] = value;
            }
        }
        return identity;
    }
}
