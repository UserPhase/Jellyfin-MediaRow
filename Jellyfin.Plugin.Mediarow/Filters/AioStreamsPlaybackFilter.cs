using System.Diagnostics;
using System.Net;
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
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Common;
using Microsoft.AspNetCore.Http;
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
            context.ActionDescriptor is not ControllerActionDescriptor descriptor)
        {
            await next();
            return;
        }

        if (descriptor.ControllerName == "Videos" &&
            descriptor.ActionName is "GetVideoStream" or "GetVideoStreamByContainer" or "HeadVideoStream" or "HeadVideoStreamByContainer")
        {
            TryAttachActiveLiveStreamForStaticVideo(context);
            await next();
            return;
        }

        if (descriptor.ControllerName == "MediaInfo" && descriptor.ActionName == "OpenLiveStream")
        {
            await HandleOpenLiveStreamAsync(context, next).ConfigureAwait(false);
            return;
        }

        if (descriptor.ControllerName != "MediaInfo" ||
            descriptor.ActionName is not ("GetPlaybackInfo" or "GetPostedPlaybackInfo") ||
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
                    else
                    {
                        var matched = candidates.FirstOrDefault(source => source.Id.Equals(selected, StringComparison.OrdinalIgnoreCase));
                        if (matched == null)
                        {
                            // The cached addon list may predate the client's choice (or its link expired): refresh once.
                            var refreshed = await provider.GetMediaSourcesAsync(item, true, context.HttpContext.RequestAborted).ConfigureAwait(false);
                            candidates = refreshed as MediaSourceInfo[] ?? refreshed.ToArray();
                            matched = candidates.FirstOrDefault(source => source.Id.Equals(selected, StringComparison.OrdinalIgnoreCase));

                            if (matched == null)
                            {
                                if (candidates.Length == 0)
                                {
                                    context.Result = new NotFoundObjectResult(new { Error = "No playable HTTP streams were returned for this title." });
                                    return;
                                }

                                logger.LogInformation("[Mediarow] Selected stream {SourceId} is no longer offered for item {ItemId}; using the best available stream", selected, itemId);
                                matched = candidates[0];
                            }
                        }

                        // Always canonicalize casing to matched.Id because Jellyfin's MediaInfoController.GetPostedPlaybackInfo
                        // matches mediaSourceId with case-sensitive StringComparison.Ordinal before calling OpenMediaSource.
                        context.ActionArguments["mediaSourceId"] = matched.Id;
                        if (bodyMediaSourceProp?.CanWrite == true)
                        {
                            bodyMediaSourceProp.SetValue(body, matched.Id);
                        }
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
                var filtered = result.MediaSources.Where(source =>
                    !string.IsNullOrEmpty(source.LiveStreamId) ||
                    candidates.Any(candidate => candidate.Id.Equals(source.Id, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (filtered.Length == 0)
                {
                    result.MediaSources = filtered;
                    result.ErrorCode = PlaybackErrorCode.NoCompatibleStream;
                }
                else
                {
                    var isAndroidMobile = IsJellyfinAndroidMobileClient(context.HttpContext.Request);
                    for (var i = 0; i < filtered.Length; i++)
                    {
                        var source = filtered[i];
                        if (!string.IsNullOrEmpty(source.LiveStreamId))
                        {
                            provider.BindPlaySession(source.LiveStreamId, result.PlaySessionId, originalItemId, itemId);
                        }

                        filtered[i] = PrepareClientMediaSource(source, item, isAndroidMobile);
                    }

                    if (resolvedFromVirtual && originalItemId != itemId &&
                        filtered.All(source => string.IsNullOrEmpty(source.LiveStreamId)))
                    {
                        var resolvedUserId = ResolveCallerUserId(context);
                        provider.RememberVirtualResolution(resolvedUserId, itemId, originalItemId);
                    }

                    result.MediaSources = filtered;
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

    private async Task HandleOpenLiveStreamAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        context.ActionArguments.TryGetValue("openLiveStreamDto", out var dtoArg);
        context.ActionArguments.TryGetValue("openToken", out var openTokenArg);
        var openToken = !string.IsNullOrWhiteSpace(openTokenArg as string)
            ? openTokenArg as string
            : dtoArg?.GetType().GetProperty("OpenToken")?.GetValue(dtoArg) as string;

        context.ActionArguments.TryGetValue("itemId", out var itemIdArg);
        var dtoItemIdProp = dtoArg?.GetType().GetProperty("ItemId");
        var requestedItemId = itemIdArg is Guid argGuid && argGuid != Guid.Empty
            ? argGuid
            : dtoItemIdProp?.GetValue(dtoArg) is Guid dtoGuid && dtoGuid != Guid.Empty
                ? dtoGuid
                : Guid.Empty;

        var verifiedOriginalItemId = Guid.Empty;
        var verifiedNativeItemId = Guid.Empty;
        if (provider.TryParseOpenTokenItemId(openToken, out var tokenNativeId) &&
            libraryManager.GetItemById(tokenNativeId) is { } tokenNativeItem &&
            provider.IsMediarowItem(tokenNativeItem))
        {
            if (requestedItemId != Guid.Empty &&
                requestedItemId != tokenNativeId &&
                libraryManager.GetItemById(requestedItemId) == null &&
                IsVerifiedVirtualAliasForNative(context, requestedItemId, tokenNativeItem))
            {
                verifiedOriginalItemId = requestedItemId;
                verifiedNativeItemId = tokenNativeId;
                if (context.ActionArguments.ContainsKey("itemId"))
                {
                    context.ActionArguments["itemId"] = tokenNativeId;
                }

                if (dtoItemIdProp?.CanWrite == true)
                {
                    dtoItemIdProp.SetValue(dtoArg, tokenNativeId);
                }
            }
            else if ((requestedItemId == Guid.Empty || requestedItemId == tokenNativeId) &&
                     provider.TryGetRecentVirtualResolution(ResolveCallerUserId(context), tokenNativeId, out var recentOriginalId) &&
                     recentOriginalId != tokenNativeId &&
                     IsVerifiedVirtualAliasForNative(context, recentOriginalId, tokenNativeItem))
            {
                verifiedOriginalItemId = recentOriginalId;
                verifiedNativeItemId = tokenNativeId;
            }
        }

        var executed = await next().ConfigureAwait(false);
        if (executed.Exception != null ||
            executed.Result is not ObjectResult objectResult ||
            objectResult.Value is not LiveStreamResponse { MediaSource: { } liveSource } ||
            !provider.TryGetActiveStream(liveSource.LiveStreamId, out var handle))
        {
            return;
        }

        context.ActionArguments.TryGetValue("playSessionId", out var sessionArg);
        var playSessionId = !string.IsNullOrWhiteSpace(sessionArg as string)
            ? sessionArg as string
            : dtoArg?.GetType().GetProperty("PlaySessionId")?.GetValue(dtoArg) as string;
        var boundOriginalItemId = verifiedOriginalItemId != Guid.Empty && handle.ItemId == verifiedNativeItemId
            ? verifiedOriginalItemId
            : handle.OriginalItemId;
        provider.BindPlaySession(liveSource.LiveStreamId, playSessionId, boundOriginalItemId, handle.ItemId);

        var item = libraryManager.GetItemById(handle.ItemId);
        var sanitized = PrepareClientMediaSource(liveSource, item, IsJellyfinAndroidMobileClient(context.HttpContext.Request));
        if (!ReferenceEquals(sanitized, liveSource))
        {
            objectResult.Value = new LiveStreamResponse(sanitized);
        }
    }

    private Guid ResolveCallerUserId(ActionExecutingContext context)
    {
        Guid requestedUserId = context.ActionArguments.TryGetValue("userId", out var userIdObj) && userIdObj is Guid parsed
            ? parsed
            : Guid.Empty;
        if (guard != null)
        {
            var access = guard.Resolve(context.HttpContext.User, requestedUserId);
            if (access.Succeeded)
            {
                return access.Context!.UserId;
            }
        }

        if (UserPermissionGuard.TryGetCallerId(context.HttpContext.User, out var callerId))
        {
            return callerId;
        }

        return requestedUserId;
    }

    private bool IsVerifiedVirtualAliasForNative(ActionExecutingContext context, Guid virtualItemId, BaseItem nativeItem)
    {
        BaseItemDto? virtualDto = itemCache?.GetItem(virtualItemId);
        if (virtualDto == null && virtualResumeTracker != null)
        {
            var userId = ResolveCallerUserId(context);
            if (userId != Guid.Empty)
            {
                virtualDto = virtualResumeTracker.GetTrackedItem(userId, virtualItemId);
            }
        }

        if (virtualDto == null || !SearchResultFactory.IsDynamicItem(virtualDto))
        {
            return false;
        }

        if (guard != null && context.HttpContext.User.Identity?.IsAuthenticated == true)
        {
            var access = guard.Resolve(context.HttpContext.User);
            if (!access.Succeeded || !guard.CanView(access.Context!, virtualDto))
            {
                return false;
            }
        }

        return VirtualMatchesNativeItem(virtualDto, nativeItem);
    }

    private bool VirtualMatchesNativeItem(BaseItemDto virtualDto, BaseItem nativeItem)
    {
        if (virtualDto.Type == BaseItemKind.Movie && nativeItem is Movie)
        {
            return HasMatchingProviderId(virtualDto.ProviderIds, nativeItem.ProviderIds, ["Imdb", "Tmdb", "Tvdb", "AniList"]);
        }

        if (virtualDto.Type == BaseItemKind.Episode && nativeItem is Episode nativeEpisode)
        {
            if (HasMatchingProviderId(virtualDto.ProviderIds, nativeEpisode.ProviderIds, ["Tvdb", "Tmdb", "Stremio"]))
            {
                return true;
            }

            if (virtualDto.ParentIndexNumber is not int season || virtualDto.IndexNumber is not int episode ||
                season != nativeEpisode.ParentIndexNumber || episode != nativeEpisode.IndexNumber)
            {
                return false;
            }

            if (virtualDto.SeriesId is Guid virtualSeriesId && virtualSeriesId != Guid.Empty &&
                virtualSeriesId == nativeEpisode.SeriesId)
            {
                return true;
            }

            var nativeSeries = nativeEpisode.SeriesId != Guid.Empty
                ? libraryManager.GetItemById(nativeEpisode.SeriesId) as Series
                : null;
            if (nativeSeries?.ProviderIds == null || nativeSeries.ProviderIds.Count == 0)
            {
                return false;
            }

            foreach (var providerName in new[] { "Imdb", "Tmdb", "Tvdb", "AniList" })
            {
                if (virtualDto.ProviderIds?.TryGetValue("Series" + providerName, out var virtualSeriesProviderId) == true &&
                    !string.IsNullOrWhiteSpace(virtualSeriesProviderId) &&
                    nativeSeries.ProviderIds.TryGetValue(providerName, out var nativeSeriesProviderId) &&
                    !string.IsNullOrWhiteSpace(nativeSeriesProviderId) &&
                    string.Equals(virtualSeriesProviderId.Trim(), nativeSeriesProviderId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (virtualDto.SeriesId is Guid cachedSeriesId && cachedSeriesId != Guid.Empty &&
                itemCache?.GetItem(cachedSeriesId) is { Type: BaseItemKind.Series } cachedSeries &&
                HasMatchingProviderId(cachedSeries.ProviderIds, nativeSeries.ProviderIds, ["Imdb", "Tmdb", "Tvdb", "AniList"]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasMatchingProviderId(
        IReadOnlyDictionary<string, string>? left,
        IReadOnlyDictionary<string, string>? right,
        string[] providerNames)
    {
        if (left == null || right == null || left.Count == 0 || right.Count == 0)
        {
            return false;
        }

        foreach (var name in providerNames)
        {
            var leftVal = left.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
            var rightVal = right.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
            if (!string.IsNullOrWhiteSpace(leftVal) &&
                !string.IsNullOrWhiteSpace(rightVal) &&
                string.Equals(leftVal.Trim(), rightVal.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void TryAttachActiveLiveStreamForStaticVideo(ActionExecutingContext context)
    {
        if (!context.ActionArguments.TryGetValue("static", out var staticArg) || staticArg is not true)
        {
            return;
        }

        if (!context.ActionArguments.TryGetValue("itemId", out var itemArg) || itemArg is not Guid requestedItemId)
        {
            return;
        }

        var isAuthenticated = context.HttpContext.User.Identity?.IsAuthenticated == true;
        if (context.ActionArguments.TryGetValue("liveStreamId", out var existingLiveObj) &&
            existingLiveObj is string existingLive &&
            !string.IsNullOrWhiteSpace(existingLive))
        {
            if (!provider.TryGetActiveStream(existingLive, out var existingHandle) ||
                (requestedItemId != existingHandle.ItemId && requestedItemId != existingHandle.OriginalItemId))
            {
                return;
            }

            if (!CanAccessActiveStream(context, existingHandle, isAuthenticated))
            {
                return;
            }

            if (requestedItemId != existingHandle.ItemId)
            {
                context.ActionArguments["itemId"] = existingHandle.ItemId;
            }

            if (context.ActionArguments.TryGetValue("mediaSourceId", out var existingSourceArg) &&
                existingSourceArg is string existingSource &&
                !string.IsNullOrWhiteSpace(existingSource) &&
                existingHandle.SourceId.Equals(existingSource, StringComparison.OrdinalIgnoreCase))
            {
                context.ActionArguments["mediaSourceId"] = existingHandle.SourceId;
            }

            return;
        }

        context.ActionArguments.TryGetValue("playSessionId", out var playSessionArg);
        context.ActionArguments.TryGetValue("mediaSourceId", out var mediaSourceArg);
        var playSessionId = playSessionArg as string;
        var mediaSourceId = mediaSourceArg as string;

        // Unauthenticated static stream requests (e.g. external players without ApiKey) must present a
        // matching 128-bit playSessionId; authenticated requests may also fall back to (itemId, mediaSourceId).
        if (!provider.TryResolveActiveStream(requestedItemId, playSessionId, mediaSourceId, allowSessionlessLookup: isAuthenticated, out var handle))
        {
            return;
        }

        if (!CanAccessActiveStream(context, handle, isAuthenticated))
        {
            return;
        }

        context.ActionArguments["liveStreamId"] = handle.LiveStreamId;
        context.ActionArguments["mediaSourceId"] = handle.SourceId;
        if (requestedItemId != handle.ItemId)
        {
            context.ActionArguments["itemId"] = handle.ItemId;
        }
    }

    private bool CanAccessActiveStream(
        ActionExecutingContext context,
        DynamicAioStreamsMediaSourceProvider.ActiveStreamHandle handle,
        bool isAuthenticated)
    {
        if (!isAuthenticated || guard == null)
        {
            return true;
        }

        var access = guard.Resolve(context.HttpContext.User);
        if (!access.Succeeded)
        {
            return false;
        }

        var nativeItem = libraryManager.GetItemById(handle.ItemId);
        var user = userManager?.GetUserById(access.Context!.UserId);
        return guard.CanView(access.Context!, new BaseItemDto { Id = handle.ItemId }) &&
            (nativeItem == null || userManager == null || (user != null && nativeItem.IsVisibleStandalone(user)));
    }

    private MediaSourceInfo PrepareClientMediaSource(MediaSourceInfo source, BaseItem? item, bool isAndroidMobile)
    {
        var isRelayed = provider.IsRelayUrl(source.Path);
        var isManifest = DynamicAioStreamsMediaSourceProvider.IsManifestContainer(source.Container, source.Path);

        // Route relayed non-HLS streams (and direct-play non-HLS streams on Jellyfin Android, which hardcodes
        // APPLICATION_M3U8 for MediaProtocol.Http Direct Play) through Jellyfin's /Videos/{id}/stream?static=true
        // server proxy by presenting a cloned MediaProtocol.File + IsRemote=false DTO to the client, while leaving
        // the live RemoteStream inside IMediaSourceManager untouched (Protocol=Http, loopback relay URL).
        var rewriteToServerStaticProxy = (isRelayed && !isManifest) ||
            (!isRelayed && !isManifest && source.SupportsDirectPlay && isAndroidMobile);

        if (!rewriteToServerStaticProxy && !isRelayed)
        {
            return source;
        }

        var clone = CloneMediaSource(source);
        if (rewriteToServerStaticProxy)
        {
            clone.Protocol = MediaProtocol.File;
            clone.IsRemote = false;
        }

        if (isRelayed)
        {
            clone.Path = ResolveDisplayPath(source, item);
        }

        return clone;
    }

    private string ResolveDisplayPath(MediaSourceInfo source, BaseItem? item)
    {
        if (provider.TryGetActiveStream(source.LiveStreamId, out var handle) &&
            !string.IsNullOrWhiteSpace(handle.DisplayFilename))
        {
            return handle.DisplayFilename;
        }

        if (!string.IsNullOrWhiteSpace(source.Id) &&
            itemCache?.GetAIOStreamsMapping(source.Id)?.Filename is { Length: > 0 } mappedFilename)
        {
            return mappedFilename;
        }

        if (!string.IsNullOrWhiteSpace(item?.Path))
        {
            return item.Path;
        }

        var ext = !string.IsNullOrWhiteSpace(source.Container)
            ? source.Container.Split(',', 2)[0].Trim()
            : "mkv";
        return $"stream.{ext}";
    }

    private static MediaSourceInfo CloneMediaSource(MediaSourceInfo source) =>
        JsonSerializer.Deserialize<MediaSourceInfo>(JsonSerializer.SerializeToUtf8Bytes(source)) ?? source;

    internal static bool IsJellyfinAndroidMobileClient(HttpRequest? request)
    {
        if (request?.Headers == null)
        {
            return false;
        }

        foreach (var headerName in new[] { "Authorization", "X-Emby-Authorization" })
        {
            if (request.Headers.TryGetValue(headerName, out var values))
            {
                var header = values.ToString();
                if (header.Contains("Client=\"Jellyfin Android\"", StringComparison.OrdinalIgnoreCase) ||
                    header.Contains("Client=\"Jellyfin%20Android\"", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (request.Headers.TryGetValue("User-Agent", out var userAgentValues))
        {
            var userAgent = userAgentValues.ToString();
            if (userAgent.StartsWith("Jellyfin-Android/", StringComparison.OrdinalIgnoreCase) ||
                (userAgent.Contains("Jellyfin Android", StringComparison.OrdinalIgnoreCase) &&
                 !userAgent.Contains("Android TV", StringComparison.OrdinalIgnoreCase) &&
                 !userAgent.Contains("AndroidTV", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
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
