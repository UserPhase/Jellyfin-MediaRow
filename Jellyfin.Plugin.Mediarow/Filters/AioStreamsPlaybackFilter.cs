using System.Diagnostics;
using System.Net;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Filters;

/// <summary>Selects a native AIOStreams source before Jellyfin negotiates client capabilities.</summary>
public sealed class AioStreamsPlaybackFilter(
    ILibraryManager libraryManager,
    DynamicAioStreamsMediaSourceProvider provider,
    ILogger<AioStreamsPlaybackFilter> logger,
    DynamicItemCache? itemCache = null,
    PlaybackItemResolver? playbackResolver = null,
    UserPermissionGuard? guard = null,
    IUserManager? userManager = null,
    VirtualResumeTracker? virtualResumeTracker = null) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var config = MediarowPlugin.Instance?.Configuration;
        if (config?.Enabled == false ||
            config?.StreamProvider != StreamProvider.AIOStreams ||
            context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "MediaInfo", ActionName: "GetPlaybackInfo" or "GetPostedPlaybackInfo" } descriptor ||
            !context.ActionArguments.TryGetValue("itemId", out var argument) || argument is not Guid itemId)
        {
            await next();
            return;
        }

        var originalItemId = itemId;
        var item = libraryManager.GetItemById(itemId);
        bool resolvedFromVirtual = false;
        UserSessionContext? preResolvedSession = null;
        BaseItemDto? cached = null;
        bool fromResumeSnapshot = false;
        if (item == null)
        {
            var cacheHit = itemCache?.GetItem(itemId);
            if (cacheHit != null && SearchResultFactory.IsDynamicItem(cacheHit))
            {
                cached = cacheHit;
            }
            else if (virtualResumeTracker != null)
            {
                Guid snapshotUserId = context.ActionArguments.TryGetValue("userId", out var snapshotUserArg) && snapshotUserArg is Guid parsedSnapshotUser
                    ? parsedSnapshotUser
                    : Guid.Empty;
                if (guard != null)
                {
                    var snapshotAccess = guard.Resolve(context.HttpContext.User, snapshotUserId);
                    if (snapshotAccess.Succeeded)
                    {
                        preResolvedSession = snapshotAccess.Context!;
                        var tracked = virtualResumeTracker.GetTrackedItem(preResolvedSession.UserId, itemId);
                        if (tracked != null && SearchResultFactory.IsDynamicItem(tracked))
                        {
                            cached = tracked;
                            fromResumeSnapshot = true;
                        }
                    }
                }
                else if (snapshotUserId != Guid.Empty)
                {
                    var tracked = virtualResumeTracker.GetTrackedItem(snapshotUserId, itemId);
                    if (tracked != null && SearchResultFactory.IsDynamicItem(tracked))
                    {
                        cached = tracked;
                        fromResumeSnapshot = true;
                    }
                }
            }
        }

        if (item == null && cached != null)
        {
            Guid requestedUserId = context.ActionArguments.TryGetValue("userId", out var userIdObj) && userIdObj is Guid extracted
                ? extracted
                : Guid.Empty;
            UserSessionContext? session = preResolvedSession;
            if (guard != null)
            {
                if (session == null)
                {
                    var access = guard.Resolve(context.HttpContext.User, requestedUserId);
                    if (!access.Succeeded)
                    {
                        context.Result = access.Failure == UserAccessFailure.Unauthenticated ? new UnauthorizedResult() : new ForbidResult();
                        return;
                    }

                    session = access.Context!;
                }

                if (!guard.CanView(session, cached))
                {
                    context.Result = new NotFoundResult();
                    return;
                }
            }

            if (!config.EnablePersistence)
            {
                context.Result = new ObjectResult(new { Error = "Enable library integration (persistence) in Mediarow settings for AIOStreams playback." }) { StatusCode = 409 };
                return;
            }

            if (cached.Type is not (BaseItemKind.Movie or BaseItemKind.Episode) || playbackResolver == null)
            {
                context.Result = new ObjectResult(new { Error = "This virtual title must be prepared before playback. Open it and try again." }) { StatusCode = 409 };
                return;
            }

            try
            {
                BaseItem? resolved;
                if (cached.Type == BaseItemKind.Movie)
                {
                    provider.PrefetchMovieStreams(cached.ProviderIds?.GetValueOrDefault("Imdb"));
                    var resolveInput = fromResumeSnapshot ? VirtualItemProjection.WithoutUserData(cached) : cached;
                    resolved = await playbackResolver.ResolveAsync(
                        resolveInput,
                        context.HttpContext.RequestAborted,
                        alreadyEnriched: fromResumeSnapshot).ConfigureAwait(false);
                }
                else
                {
                    var parentSeries = ResolveVirtualParentSeries(cached, itemCache, virtualResumeTracker, session?.UserId ?? Guid.Empty);
                    if (parentSeries == null || cached.ParentIndexNumber is not int seasonNumber || cached.IndexNumber is not int episodeNumber)
                    {
                        context.Result = new ObjectResult(new { Error = "This virtual episode must be prepared from its series before playback." }) { StatusCode = 409 };
                        return;
                    }

                    if (guard != null && session != null && !guard.CanView(session, parentSeries))
                    {
                        context.Result = new NotFoundResult();
                        return;
                    }

                    var resolvedSeries = await playbackResolver.ResolveAsync(parentSeries, context.HttpContext.RequestAborted).ConfigureAwait(false);
                    if (resolvedSeries == null)
                    {
                        context.Result = new ObjectResult(new { Error = "The title is waiting for the Jellyfin library scan. Retry shortly." }) { StatusCode = 409 };
                        return;
                    }

                    if (guard != null && session != null)
                    {
                        var currentSeriesAccess = guard.Resolve(context.HttpContext.User, session.UserId);
                        var seriesUser = userManager?.GetUserById(session.UserId);
                        if (!currentSeriesAccess.Succeeded ||
                            !guard.CanView(currentSeriesAccess.Context!, new BaseItemDto { Id = resolvedSeries.Id, Type = BaseItemKind.Series }) ||
                            (userManager != null && (seriesUser == null || !resolvedSeries.IsVisibleStandalone(seriesUser))))
                        {
                            context.Result = new NotFoundResult();
                            return;
                        }
                    }

                    resolved = libraryManager.GetItemsResult(new InternalItemsQuery
                        {
                            ParentId = resolvedSeries.Id,
                            Recursive = true,
                            IncludeItemTypes = [BaseItemKind.Episode]
                        }).Items
                        .OfType<Episode>()
                        .FirstOrDefault(episode => !episode.IsMissingEpisode &&
                            episode.ParentIndexNumber == seasonNumber &&
                            episode.IndexNumber == episodeNumber);
                }

                if (resolved == null)
                {
                    context.Result = new ObjectResult(new { Error = "The title is waiting for the Jellyfin library scan. Retry shortly." }) { StatusCode = 409 };
                    return;
                }

                if (guard != null && session != null)
                {
                    var current = guard.Resolve(context.HttpContext.User, session.UserId);
                    var user = userManager?.GetUserById(session.UserId);
                    if (!current.Succeeded ||
                        !guard.CanView(current.Context!, new BaseItemDto { Id = resolved.Id, Type = cached.Type }) ||
                        (userManager != null && (user == null || !resolved.IsVisibleStandalone(user))))
                    {
                        context.Result = new NotFoundResult();
                        return;
                    }
                }

                item = resolved;
                itemId = resolved.Id;
                context.ActionArguments["itemId"] = itemId;
                resolvedFromVirtual = true;
            }
            catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("[Mediarow] Could not prepare virtual playback item {ItemId} ({ErrorType})", itemId, ex.GetType().Name);
                context.Result = PlaybackError(ex, "The title could not be prepared. Check persistence, library folders, and metadata settings.");
                return;
            }
        }

        if (item == null || !provider.IsMediarowItem(item))
        {
            await next();
            return;
        }

        // Verify caller authorization and native item visibility before triggering upstream AIOStreams
        // resolution so restricted/unauthenticated users cannot probe hidden persisted .strm titles.
        if (!resolvedFromVirtual && guard != null)
        {
            Guid nativeRequestedUserId = context.ActionArguments.TryGetValue("userId", out var nativeUserObj) && nativeUserObj is Guid extractedNative
                ? extractedNative
                : Guid.Empty;
            var nativeAccess = guard.Resolve(context.HttpContext.User, nativeRequestedUserId);
            if (!nativeAccess.Succeeded)
            {
                await next();
                return;
            }

            var nativeUser = userManager?.GetUserById(nativeAccess.Context!.UserId);
            if (!guard.CanView(nativeAccess.Context!, new BaseItemDto { Id = item.Id }) ||
                (userManager != null && (nativeUser == null || !item.IsVisibleStandalone(nativeUser))))
            {
                await next();
                return;
            }
        }

        var started = Stopwatch.GetTimestamp();
        var playId = PlaybackTrace.ForRequest(context.HttpContext, itemId);
        PlaybackTrace.Remember(itemId, playId, playbackInfo: true);
        try
        {
            var sources = await provider.GetMediaSources(item, context.HttpContext.RequestAborted).ConfigureAwait(false);
            var candidates = sources as MediaSourceInfo[] ?? sources.ToArray();
            if (candidates.Length == 0)
            {
                context.Result = new NotFoundObjectResult(new { Error = "No playable HTTP streams were returned for this title." });
                return;
            }

            if (descriptor.ActionName is "GetPostedPlaybackInfo" or "GetPlaybackInfo")
            {
                context.ActionArguments.TryGetValue("playbackInfoDto", out var body);
                context.ActionArguments.TryGetValue("mediaSourceId", out var selectedArgument);
                context.ActionArguments.TryGetValue("liveStreamId", out var liveArgument);
                var bodyMediaSourceProp = body?.GetType().GetProperty("MediaSourceId");
                var bodyLiveStreamProp = body?.GetType().GetProperty("LiveStreamId");
                var bodyAutoOpenProp = body?.GetType().GetProperty("AutoOpenLiveStream");
                var selectedArgumentValue = selectedArgument as string;
                var liveArgumentValue = liveArgument as string;
                var selected = !string.IsNullOrWhiteSpace(selectedArgumentValue)
                    ? selectedArgumentValue
                    : bodyMediaSourceProp?.GetValue(body) as string;
                var liveStream = !string.IsNullOrWhiteSpace(liveArgumentValue)
                    ? liveArgumentValue
                    : bodyLiveStreamProp?.GetValue(body) as string;

                if (!string.IsNullOrWhiteSpace(liveStream))
                {
                    if (string.IsNullOrWhiteSpace(liveArgumentValue) && context.ActionArguments.ContainsKey("liveStreamId"))
                    {
                        context.ActionArguments["liveStreamId"] = liveStream;
                    }
                }
                else
                {
                    if (IsDefaultMediaSourceSelection(selected, itemId, originalItemId))
                    {
                        context.ActionArguments["mediaSourceId"] = candidates[0].Id;
                        if (bodyMediaSourceProp?.CanWrite == true)
                        {
                            bodyMediaSourceProp.SetValue(body, candidates[0].Id);
                        }
                    }
                    else if (!candidates.Any(source => source.Id.Equals(selected, StringComparison.OrdinalIgnoreCase)))
                    {
                        // The cached addon list may predate the client's choice (or its link expired): refresh once.
                        var refreshed = await provider.GetMediaSourcesAsync(item, true, context.HttpContext.RequestAborted).ConfigureAwait(false);
                        candidates = refreshed as MediaSourceInfo[] ?? refreshed.ToArray();

                        if (!candidates.Any(source => source.Id.Equals(selected, StringComparison.OrdinalIgnoreCase)))
                        {
                            if (candidates.Length == 0)
                            {
                                context.Result = new NotFoundObjectResult(new { Error = "No playable HTTP streams were returned for this title." });
                                return;
                            }

                            logger.LogInformation("[Mediarow] Selected stream {SourceId} is no longer offered for item {ItemId}; using the best available stream", selected, itemId);
                            context.ActionArguments["mediaSourceId"] = candidates[0].Id;
                            if (bodyMediaSourceProp?.CanWrite == true)
                            {
                                bodyMediaSourceProp.SetValue(body, candidates[0].Id);
                            }
                        }
                        else if (string.IsNullOrWhiteSpace(selectedArgumentValue) && context.ActionArguments.ContainsKey("mediaSourceId"))
                        {
                            context.ActionArguments["mediaSourceId"] = selected;
                        }
                    }
                    else if (string.IsNullOrWhiteSpace(selectedArgumentValue) && context.ActionArguments.ContainsKey("mediaSourceId"))
                    {
                        context.ActionArguments["mediaSourceId"] = selected;
                    }

                    // Negotiate with real tracks in this request, not a later client-specific live-stream request.
                    context.ActionArguments["autoOpenLiveStream"] = true;
                    if (bodyAutoOpenProp?.CanWrite == true)
                    {
                        bodyAutoOpenProp.SetValue(body, true);
                    }
                }
            }

            context.HttpContext.Items[LanguagePreferenceFilter.CandidatesKey] = candidates;
            context.HttpContext.Features.Set(new DynamicAioStreamsMediaSourceProvider.PlaybackSources(itemId, candidates));
            var executed = await next().ConfigureAwait(false);
            if (executed.Exception is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested)
            {
                return;
            }

            if (executed.Exception is HttpRequestException or InvalidOperationException or ArgumentException or OperationCanceledException or FfmpegException)
            {
                logger.LogWarning("[Mediarow] Native source preparation failed for item {ItemId} ({ErrorType})", itemId, executed.Exception.GetType().Name);
                executed.ExceptionHandled = true;
                executed.Result = PlaybackError(executed.Exception, "The selected stream could not be opened or probed. Reload the title or select another stream.");
                return;
            }
            if (executed.Result is ObjectResult { Value: PlaybackInfoResponse result })
            {
                result.MediaSources = result.MediaSources.Where(source =>
                    !string.IsNullOrEmpty(source.LiveStreamId) ||
                    candidates.Any(candidate => candidate.Id.Equals(source.Id, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (result.MediaSources.Count == 0)
                {
                    result.ErrorCode = PlaybackErrorCode.NoCompatibleStream;
                }
            }
        }
        catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or ArgumentException or FfmpegException)
        {
            logger.LogWarning("[Mediarow] Native playback failed for item {ItemId} ({ErrorType})", itemId, ex.GetType().Name);
            context.Result = PlaybackError(ex, "AIOStreams playback could not be prepared. Check addon settings or reload the title.");
        }
        finally
        {
            var remaining = context.HttpContext.Features.Get<DynamicAioStreamsMediaSourceProvider.PlaybackSources>();
            if (remaining != null)
            {
                var unconsumed = Interlocked.Exchange(ref remaining.Probe, null);
                if (unconsumed?.RelayPath != null)
                {
                    provider.RevokeUnusedRelay(unconsumed.RelayPath);
                }
            }

            context.HttpContext.Features.Set<DynamicAioStreamsMediaSourceProvider.PlaybackSources>(null);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            PlaybackTrace.AddServerTiming(context.HttpContext, "mr-playbackinfo", elapsed);
            logger.LogDebug("[Mediarow] Play {PlayId}: AIOStreams {Action} for item {ItemId} in {Elapsed:F2} ms",
                playId, descriptor.ActionName, itemId, elapsed);
        }
    }

    private static bool IsDefaultMediaSourceSelection(string? selected, Guid itemId, Guid originalItemId)
    {
        if (string.IsNullOrWhiteSpace(selected))
        {
            return true;
        }

        var trimmed = selected.Trim();
        if (trimmed.Equals(itemId.ToString("N"), StringComparison.OrdinalIgnoreCase) ||
            (originalItemId != itemId && trimmed.Equals(originalItemId.ToString("N"), StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return Guid.TryParse(trimmed, out var parsed) && (parsed == itemId || parsed == originalItemId);
    }

    private static BaseItemDto? ResolveVirtualParentSeries(
        BaseItemDto episode,
        DynamicItemCache? cache,
        VirtualResumeTracker? resumeTracker,
        Guid userId)
    {
        if (episode.SeriesId is Guid seriesId && seriesId != Guid.Empty)
        {
            if (cache?.GetItem(seriesId) is { Type: BaseItemKind.Series } cached)
            {
                return cached;
            }

            if (userId != Guid.Empty &&
                resumeTracker?.GetTrackedItem(userId, seriesId) is { Type: BaseItemKind.Series } tracked &&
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
            ProviderIds = providerIds
        };
    }

    private static ObjectResult PlaybackError(Exception exception, string message)
        => exception is HttpRequestException { StatusCode: HttpStatusCode.GatewayTimeout }
            ? new ObjectResult(new { Error = "AIOStreams lookup timed out. Retry or check the addon connection." }) { StatusCode = 504 }
            : new ObjectResult(new { Error = message }) { StatusCode = 502 };
}
