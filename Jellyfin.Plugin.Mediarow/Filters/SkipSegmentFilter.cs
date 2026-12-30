using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Filters;

/// <summary>
/// Thin fallback on the standard media-segment endpoint. Persisted library items normally get their online markers
/// straight from Jellyfin's MediaSegments table (written by <see cref="MediarowSegmentStore"/> and the
/// <c>MediarowSegmentProvider</c>); this filter remaps AIOStreams/virtual media-source ids, flags eligible sources,
/// removes Mediarow rows shadowed by another provider, and fills cold misses (persisting them in the background).
/// Markers from other providers (e.g. Intro Skipper) always win.
/// </summary>
public sealed class SkipSegmentFilter(
    ILibraryManager libraryManager,
    SkipSegmentService segments,
    DynamicItemCache itemCache,
    ILogger<SkipSegmentFilter>? logger = null,
    MediarowSegmentStore? store = null,
    PersistenceService? persistenceService = null,
    DynamicAioStreamsMediaSourceProvider? nativeAioProvider = null)
    : IAsyncActionFilter, IOrderedFilter
{
    private static readonly MediaSegmentType[] OnlineTypes =
        [MediaSegmentType.Intro, MediaSegmentType.Recap, MediaSegmentType.Outro, MediaSegmentType.Preview];

    public int Order => 1;

    public PluginConfiguration? Config { get; init; }

    /// <summary>Background persistence started by the last cold lookup (exposed for tests).</summary>
    internal Task? PendingPersist { get; private set; }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var config = Config ?? MediarowPlugin.Instance?.Configuration;
        var action = (context.ActionDescriptor as ControllerActionDescriptor)?.ActionName;
        if (config is not { Enabled: true, EnableOnlineSkipSegments: true } ||
            action is not ("GetItemSegments" or "GetPlaybackInfo" or "GetPostedPlaybackInfo" or "OpenLiveStream"))
        {
            await next().ConfigureAwait(false);
            return;
        }

        if (action == "OpenLiveStream")
        {
            var openExecuted = await next().ConfigureAwait(false);
            if (openExecuted.Exception == null &&
                openExecuted.Result is ObjectResult { Value: LiveStreamResponse { MediaSource: { } liveSource } })
            {
                var openItem = ResolveOpenLiveStreamItem(context, liveSource);
                if (SkipSegmentService.BuildRequest(openItem as Video, libraryManager) != null)
                {
                    liveSource.HasSegments = true;
                }
            }

            return;
        }

        if (!context.ActionArguments.TryGetValue("itemId", out var idValue) || idValue is not Guid itemId)
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Jellyfin Web asks for segments with the media-source id; map stream ids back to the library item.
        if (action == "GetItemSegments" && libraryManager.GetItemById(itemId) == null && ResolveItem(itemId) is { } mapped)
        {
            itemId = mapped.Id;
            context.ActionArguments["itemId"] = itemId;
        }

        var executed = await next().ConfigureAwait(false);
        if (executed.Exception != null)
        {
            return;
        }

        if (action is "GetPlaybackInfo" or "GetPostedPlaybackInfo")
        {
            if (executed.Result is ObjectResult { Value: PlaybackInfoResponse playback } &&
                SkipSegmentService.BuildRequest(libraryManager.GetItemById(itemId) as Video, libraryManager) != null)
            {
                foreach (var source in playback.MediaSources ?? [])
                {
                    source.HasSegments = true;
                }
            }

            return;
        }

        if (executed.Result is not ObjectResult { Value: QueryResult<MediaSegmentDto> found } ||
            libraryManager.GetItemById(itemId) is not { } item || item is not (Episode or Movie))
        {
            return;
        }

        var existing = found.Items ?? [];
        var foreignTypes = existing.Where(segment => !MediarowSegmentStore.IsOwnSegment(segment))
            .Select(segment => segment.Type)
            .ToHashSet();
        var deduped = existing
            .Where(segment => !MediarowSegmentStore.IsOwnSegment(segment) || !foreignTypes.Contains(segment.Type))
            .ToList();
        bool changed = deduped.Count != existing.Count;

        // Mediarow already persisted markers for this item: serve them from the database, no outbound lookup.
        if (deduped.Any(MediarowSegmentStore.IsOwnSegment))
        {
            if (changed)
            {
                executed.Result = new OkObjectResult(new QueryResult<MediaSegmentDto>(deduped));
            }

            return;
        }

        var requested = context.ActionArguments.TryGetValue("includeSegmentTypes", out var typesValue) &&
            typesValue is IEnumerable<MediaSegmentType> types && types.Any()
                ? types.ToHashSet()
                : null;
        MediaSegmentDto[]? merged = null;
        try
        {
            merged = await AddSegmentsAsync(item, deduped, requested, context.HttpContext.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            logger?.LogWarning("[Mediarow] Online skip segment lookup failed for item {ItemId} ({ErrorType}); keeping local segments",
                item.Id, ex.GetType().Name);
        }

        if (merged != null)
        {
            executed.Result = new OkObjectResult(new QueryResult<MediaSegmentDto>(merged));
        }
        else if (changed)
        {
            executed.Result = new OkObjectResult(new QueryResult<MediaSegmentDto>(deduped));
        }
    }

    /// <summary>Returns the merged list, or null when nothing was added.</summary>
    public async Task<MediaSegmentDto[]?> AddSegmentsAsync(
        BaseItem item, IReadOnlyList<MediaSegmentDto> existing, ISet<MediaSegmentType>? requested, CancellationToken cancellationToken)
    {
        // When a local provider (e.g. Intro Skipper) already supplied the core markers, avoid blocking external
        // HTTP lookups solely for optional ones unless they were explicitly requested.
        bool explicitOptionalRequested = requested != null &&
            (requested.Contains(MediaSegmentType.Recap) || requested.Contains(MediaSegmentType.Preview));
        if (MediarowSegmentStore.HasCoreSegments(item, existing) && !explicitOptionalRequested)
        {
            return null;
        }

        var wanted = OnlineTypes
            .Where(type => (requested == null || requested.Contains(type)) && existing.All(segment => segment.Type != type))
            .ToHashSet();
        var request = SkipSegmentService.BuildRequest(item, libraryManager);
        if (wanted.Count == 0 || request == null)
        {
            return null;
        }

        var found = await segments.GetSegmentsAsync(request, cancellationToken).ConfigureAwait(false);
        SchedulePersist(item, found);

        var added = found
            .Where(segment => wanted.Contains(segment.Type))
            .Select(segment => MediarowSegmentStore.ToDto(item.Id, segment))
            .ToList();
        if (added.Count == 0)
        {
            return null;
        }

        return existing.Concat(added).OrderBy(segment => segment.StartTicks).ToArray();
    }

    private void SchedulePersist(BaseItem item, IReadOnlyList<SkipSegment> found)
    {
        if (store == null || found.Count == 0 || !store.CanPersist(item))
        {
            return;
        }

        // Off the request path: the response never waits for the database write.
        PendingPersist = Task.Run(async () =>
        {
            try
            {
                await store.PersistAsync(item, found, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.LogDebug("[Mediarow] Background skip segment persistence failed for {ItemId} ({ErrorType})", item.Id, ex.GetType().Name);
            }
        });
    }

    private BaseItem? ResolveOpenLiveStreamItem(ActionExecutingContext context, MediaSourceInfo liveSource)
    {
        if (nativeAioProvider != null &&
            nativeAioProvider.TryGetActiveStream(liveSource.LiveStreamId, out var handle) &&
            libraryManager.GetItemById(handle.ItemId) is { } activeItem && activeItem is Episode or Movie)
        {
            return activeItem;
        }

        if (!string.IsNullOrWhiteSpace(liveSource.Id) &&
            Guid.TryParse(liveSource.Id, out var sourceGuid) &&
            ResolveItem(sourceGuid) is { } mappedBySource)
        {
            return mappedBySource;
        }

        if (context.ActionArguments.TryGetValue("itemId", out var argId) && argId is Guid explicitId &&
            ResolveItem(explicitId) is { } mappedByArg)
        {
            return mappedByArg;
        }

        if (context.ActionArguments.TryGetValue("openLiveStreamDto", out var dtoObj) &&
            dtoObj?.GetType().GetProperty("ItemId")?.GetValue(dtoObj) is Guid dtoId &&
            dtoId != Guid.Empty &&
            ResolveItem(dtoId) is { } mappedByDto)
        {
            return mappedByDto;
        }

        return null;
    }

    private BaseItem? ResolveItem(Guid id)
    {
        if (libraryManager.GetItemById(id) is { } directItem && directItem is Episode or Movie)
        {
            return directItem;
        }

        var key = id.ToString("N");
        if (itemCache.GetAIOStreamsMapping(key) is { } mapping &&
            libraryManager.GetItemById(mapping.ItemId) is { } aioItem && aioItem is Episode or Movie)
        {
            return aioItem;
        }

        if (itemCache.GetEpisodeIdForMediaSource(key) is { } mappedEpisodeId &&
            libraryManager.GetItemById(mappedEpisodeId) is Episode directAnimeEpisode)
        {
            return directAnimeEpisode;
        }

        if (nativeAioProvider != null &&
            nativeAioProvider.TryGetNativeItemIdForOriginal(id, out var activeNativeId) &&
            libraryManager.GetItemById(activeNativeId) is { } activeNativeItem && activeNativeItem is Episode or Movie)
        {
            return activeNativeItem;
        }

        if (persistenceService != null &&
            itemCache.GetItem(id) is { } cached &&
            SearchResultFactory.IsDynamicItem(cached))
        {
            if (cached.Type == BaseItemKind.Movie &&
                persistenceService.FindExistingLibraryItem(cached) is Movie nativeMovie)
            {
                return nativeMovie;
            }

            if (cached.Type == BaseItemKind.Episode &&
                cached.ParentIndexNumber is int seasonNumber &&
                cached.IndexNumber is int episodeNumber)
            {
                var nativeSeries = ResolveNativeSeriesForVirtualEpisode(cached);
                if (nativeSeries != null)
                {
                    var nativeEpisode = libraryManager.GetItemsResult(new InternalItemsQuery
                        {
                            ParentId = nativeSeries.Id,
                            Recursive = true,
                            IncludeItemTypes = [BaseItemKind.Episode]
                        }).Items
                        .OfType<Episode>()
                        .FirstOrDefault(episode => !episode.IsMissingEpisode &&
                            episode.ParentIndexNumber == seasonNumber &&
                            episode.IndexNumber == episodeNumber);
                    if (nativeEpisode != null)
                    {
                        return nativeEpisode;
                    }
                }
            }
        }

        return null;
    }

    private Series? ResolveNativeSeriesForVirtualEpisode(BaseItemDto episode)
    {
        if (episode.SeriesId is Guid seriesId && seriesId != Guid.Empty)
        {
            if (libraryManager.GetItemById(seriesId) is Series directSeries)
            {
                return directSeries;
            }

            if (itemCache.GetItem(seriesId) is { Type: BaseItemKind.Series } cachedSeries &&
                persistenceService!.FindExistingLibraryItem(cachedSeries) is Series persistedSeries)
            {
                return persistedSeries;
            }
        }

        var providerIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in new[] { "Imdb", "Tvdb", "Tmdb", "AniList" })
        {
            if (episode.ProviderIds?.GetValueOrDefault("Series" + provider) is { Length: > 0 } value)
            {
                providerIds[provider] = value;
            }
        }

        if (providerIds.Count == 0)
        {
            return null;
        }

        return persistenceService!.FindExistingLibraryItem(new BaseItemDto
        {
            Type = BaseItemKind.Series,
            Name = episode.SeriesName,
            ProviderIds = providerIds
        }) as Series;
    }
}
