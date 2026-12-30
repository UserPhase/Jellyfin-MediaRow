using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Extensions;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Providers;

public class DynamicAioStreamsMediaSourceProvider : IMediaSourceProvider
{
    private const int MaxBackgroundProbes = 3;
    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]>>> _probes = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<MediaSourceInfo, PendingRelay> _pendingRelays = new();
    private readonly ConcurrentDictionary<string, ActiveStreamHandle> _activeStreamsByLiveId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _liveIdByPlaySession = new(StringComparer.Ordinal);
    private readonly IAIOStreamsClient _client;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaEncoder _encoder;
    private readonly IMemoryCache _cache;
    private readonly ILogger<DynamicAioStreamsMediaSourceProvider> _logger;
    private readonly DynamicItemCache _itemCache;
    private readonly AioStreamsHttpRelay _relay;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly StreamResolverService _resolver;

    public DynamicAioStreamsMediaSourceProvider(
        IAIOStreamsClient client, ILibraryManager libraryManager, IMediaEncoder encoder,
        IMemoryCache cache, ILogger<DynamicAioStreamsMediaSourceProvider> logger, DynamicItemCache itemCache,
        AioStreamsHttpRelay relay, IHttpContextAccessor? httpContextAccessor = null, StreamResolverService? resolver = null)
    {
        _httpContextAccessor = httpContextAccessor;
        _resolver = resolver ?? new StreamResolverService(client, null, Microsoft.Extensions.Logging.Abstractions.NullLogger<StreamResolverService>.Instance);
        _client = client;
        _libraryManager = libraryManager;
        _encoder = encoder;
        _cache = cache;
        _logger = logger;
        _itemCache = itemCache;
        _relay = relay;
    }

    protected virtual PluginConfiguration Config => MediarowPlugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Starts the AIOStreams lookup for a movie that is still being added to the library, so the stream list is
    /// ready (or in flight) by the time its details page asks for it.
    /// </summary>
    public void PrefetchMovieStreams(string? imdbId)
    {
        if (Config.StreamProvider != StreamProvider.AIOStreams || !_client.IsConfigured ||
            string.IsNullOrWhiteSpace(imdbId) || !imdbId.StartsWith("tt", StringComparison.Ordinal))
        {
            return;
        }

        _ = PrefetchAsync(new StreamTitle(imdbId));
    }

    /// <summary>
    /// Starts a background AIOStreams lookup for a persisted episode (e.g., top Next Up episode) so pressing Play
    /// hits the warm cache.
    /// </summary>
    public void PrefetchEpisodeStreams(BaseItem? item)
    {
        if (item is not Episode episode || Config.StreamProvider != StreamProvider.AIOStreams || !_client.IsConfigured)
        {
            return;
        }

        try
        {
            if (GetStreamTitle(episode) is { } title)
            {
                _ = PrefetchAsync(title);
            }
        }
        catch (InvalidOperationException)
        {
            // Missing IMDb ID on non-AIOStreams or incomplete item; ignore during best-effort prefetch.
        }
    }

    /// <summary>
    /// Starts a background AIOStreams lookup for the first regular episode of a persisted series when its detail page opens.
    /// </summary>
    public void PrefetchSeriesFirstEpisodeStreams(Series? series)
    {
        if (series == null || Config.StreamProvider != StreamProvider.AIOStreams || !_client.IsConfigured)
        {
            return;
        }

        var episodes = _libraryManager.GetItemsResult(new InternalItemsQuery
        {
            ParentId = series.Id,
            Recursive = true,
            IncludeItemTypes = [BaseItemKind.Episode]
        }).Items;

        var first = episodes
            .OfType<Episode>()
            .Where(episode => !episode.IsMissingEpisode)
            .OrderBy(episode => episode.ParentIndexNumber is null or <= 0 ? int.MaxValue : episode.ParentIndexNumber.Value)
            .ThenBy(episode => episode.IndexNumber ?? int.MaxValue)
            .FirstOrDefault();

        if (first != null)
        {
            PrefetchEpisodeStreams(first);
        }
    }

    /// <summary>
    /// Starts a non-blocking background AIOStreams lookup for the next episode (season, episode + 1)
    /// so credits/Up Next transitions hit the warm stream cache.
    /// </summary>
    public void PrefetchNextEpisodeStreams(BaseItem? currentItem)
    {
        if (currentItem is not Episode current ||
            Config.StreamProvider != StreamProvider.AIOStreams ||
            !_client.IsConfigured ||
            current.SeriesId == Guid.Empty ||
            current.ParentIndexNumber is not int season ||
            current.IndexNumber is not int episodeNumber ||
            episodeNumber < 1)
        {
            return;
        }

        var nextEpisodeNumber = episodeNumber + 1;
        var hasSeasonParent = current.SeasonId != Guid.Empty;
        var episodes = _libraryManager.GetItemsResult(new InternalItemsQuery
        {
            ParentId = hasSeasonParent ? current.SeasonId : current.SeriesId,
            Recursive = !hasSeasonParent,
            IncludeItemTypes = [BaseItemKind.Episode]
        }).Items;

        var nextEpisode = episodes
            .OfType<Episode>()
            .FirstOrDefault(ep => !string.IsNullOrEmpty(ep.Path) &&
                (BaseItem.FileSystem == null || !ep.IsMissingEpisode) &&
                ep.ParentIndexNumber == season &&
                ep.IndexNumber == nextEpisodeNumber);
        if (nextEpisode != null)
        {
            PrefetchEpisodeStreams(nextEpisode);
            return;
        }

        if (ReadMarker(current) != null &&
            _libraryManager.GetItemById(current.SeriesId)?.GetProviderId("Imdb") is { Length: > 0 } imdbId &&
            imdbId.StartsWith("tt", StringComparison.Ordinal))
        {
            _ = PrefetchAsync(new StreamTitle(imdbId, season, nextEpisodeNumber));
        }
    }

    private async Task PrefetchAsync(StreamTitle title)
    {
        try
        {
            await _resolver.PrefetchAsync(title, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or ArgumentException)
        {
            _logger.LogDebug("[Mediarow] Stream prefetch failed ({ErrorType})", ex.GetType().Name);
        }
    }

    /// <summary>Returns warm source choices for a detail page, or starts a lookup without waiting for it.</summary>
    internal MediaSourceInfo[]? GetDetailSources(BaseItem item)
    {
        if (GetStreamTitle(item) is not { } title)
        {
            return null;
        }

        var cached = _resolver.GetCachedResolution(item.Id, title, PreferredSourceLanguages(item));
        if (cached == null)
        {
            _ = PrefetchAsync(title);
            return null;
        }

        return BuildDetailSources(item, title, cached);
    }

    /// <summary>
    /// Returns source choices for a movie detail page, awaiting a bounded lookup on cache miss so versions appear
    /// on first open. Leaves the shared in-flight lookup running in <see cref="AIOStreamsClient"/> on timeout.
    /// </summary>
    internal async Task<MediaSourceInfo[]?> GetDetailSourcesAsync(BaseItem item, CancellationToken cancellationToken)
    {
        if (GetStreamTitle(item) is not { } title)
        {
            return null;
        }

        var preferredLanguages = PreferredSourceLanguages(item);
        var cached = _resolver.GetCachedResolution(item.Id, title, preferredLanguages);
        if (cached != null)
        {
            return BuildDetailSources(item, title, cached);
        }

        var waitMs = GetDetailLookupTimeoutMs();
        if (waitMs <= 0)
        {
            _ = PrefetchAsync(title);
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(waitMs);
        try
        {
            var resolved = await _resolver.ResolveAsync(item.Id, title, preferredLanguages, forceRefresh: false, timeout.Token).ConfigureAwait(false);
            return BuildDetailSources(item, title, resolved);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("[Mediarow] Detail stream lookup for item {ItemId} exceeded {TimeoutMs} ms; returning without versions while lookup completes in background",
                item.Id, waitMs);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("[Mediarow] Detail stream lookup unavailable for item {ItemId} ({ErrorType})", item.Id, ex.GetType().Name);
            return null;
        }
    }

    private int GetDetailLookupTimeoutMs()
    {
        var configured = Config.AioStreamsDetailsLookupTimeoutMs;
        if (configured <= 0)
        {
            return 0;
        }

        var lookupCap = Math.Clamp(Config.AioStreamsLookupTimeoutMs, 100, 30000);
        return Math.Min(Math.Clamp(configured, 1, 10000), lookupCap);
    }

    private MediaSourceInfo[] BuildDetailSources(BaseItem item, StreamTitle title, StreamResolution resolution)
    {
        // Mirror Jellyfin's SetKeyProperties for details displayed without running all media-source providers.
        var prefix = GetType().FullName!.GetMD5().ToString("N", CultureInfo.InvariantCulture) + "_";
        var sources = new MediaSourceInfo[resolution.Candidates.Count];
        for (var i = 0; i < sources.Length; i++)
        {
            var source = CreateSource(item, title, resolution.Candidates[i], registerRelay: false);
            source.OpenToken = prefix + source.OpenToken;
            sources[i] = source;
        }

        if (sources.Length > 0 && !HlsProbeService.LooksLikeOneTimeTokenUrl(resolution.Candidates[0].Url))
        {
            WarmProbe(sources[0]);
        }

        return sources;
    }

    internal sealed record PlaybackSources(Guid ItemId, IReadOnlyList<MediaSourceInfo> Sources)
    {
        public PlaybackProbe? Probe;
    }

    internal sealed record PlaybackProbe(string SourceId, Task<MediaInfo> Result, string? RelayPath = null);

    /// <summary>Revokes a preflight relay ticket that was never handed off to an opened live stream.</summary>
    internal void RevokeUnusedRelay(string? url) => _relay.RevokeUrl(url);

    internal sealed record ActiveStreamHandle(
        Guid ItemId,
        Guid OriginalItemId,
        string SourceId,
        string LiveStreamId,
        string? PlaySessionId,
        string? DisplayFilename,
        long OpenedTimestamp);

    internal bool IsRelayUrl(string? path) =>
        !string.IsNullOrEmpty(path) &&
        path.StartsWith(_relay.BaseUrl + "/Mediarow/AIOStreams/Source/", StringComparison.OrdinalIgnoreCase);

    internal static bool IsManifestContainer(string? container, string? path)
    {
        if (!string.IsNullOrWhiteSpace(container))
        {
            foreach (var part in container.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Equals("hls", StringComparison.OrdinalIgnoreCase) ||
                    part.Equals("applehttp", StringComparison.OrdinalIgnoreCase) ||
                    part.Equals("dash", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            var pathWithoutQuery = path.Split('?', 2)[0];
            if (pathWithoutQuery.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                pathWithoutQuery.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal bool IsActiveLiveStream(string? liveStreamId) =>
        !string.IsNullOrWhiteSpace(liveStreamId) && _activeStreamsByLiveId.ContainsKey(liveStreamId);

    internal bool TryGetActiveStream(string? liveStreamId, out ActiveStreamHandle handle)
    {
        if (!string.IsNullOrWhiteSpace(liveStreamId) && _activeStreamsByLiveId.TryGetValue(liveStreamId, out var found))
        {
            handle = found;
            return true;
        }

        handle = null!;
        return false;
    }

    internal bool TryParseOpenTokenItemId(string? openToken, out Guid itemId)
    {
        itemId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(openToken))
        {
            return false;
        }

        var parts = openToken.Trim().Split('_');
        if (parts.Length == 2)
        {
            return Guid.TryParseExact(parts[0], "N", out itemId) && itemId != Guid.Empty;
        }

        if (parts.Length == 3)
        {
            var ownPrefix = GetType().FullName!.GetMD5().ToString("N", CultureInfo.InvariantCulture);
            var basePrefix = typeof(DynamicAioStreamsMediaSourceProvider).FullName!.GetMD5().ToString("N", CultureInfo.InvariantCulture);
            if ((parts[0].Equals(ownPrefix, StringComparison.OrdinalIgnoreCase) ||
                 parts[0].Equals(basePrefix, StringComparison.OrdinalIgnoreCase)) &&
                Guid.TryParseExact(parts[1], "N", out itemId) &&
                itemId != Guid.Empty)
            {
                return true;
            }
        }

        itemId = Guid.Empty;
        return false;
    }

    internal void RememberVirtualResolution(Guid userId, Guid nativeItemId, Guid originalItemId)
    {
        if (nativeItemId == Guid.Empty || originalItemId == Guid.Empty || nativeItemId == originalItemId)
        {
            return;
        }

        _cache?.Set($"mediarow-virtual-open:{userId:N}:{nativeItemId:N}", originalItemId, TimeSpan.FromMinutes(15));
    }

    internal bool TryGetRecentVirtualResolution(Guid userId, Guid nativeItemId, out Guid originalItemId)
    {
        if (nativeItemId != Guid.Empty &&
            _cache != null &&
            _cache.TryGetValue<Guid>($"mediarow-virtual-open:{userId:N}:{nativeItemId:N}", out var found) &&
            found != Guid.Empty)
        {
            originalItemId = found;
            return true;
        }

        originalItemId = Guid.Empty;
        return false;
    }

    internal bool TryGetNativeItemIdForOriginal(Guid originalItemId, out Guid nativeItemId)
    {
        if (originalItemId != Guid.Empty)
        {
            ActiveStreamHandle? newest = null;
            foreach (var candidate in _activeStreamsByLiveId.Values)
            {
                if (candidate.OriginalItemId == originalItemId &&
                    candidate.ItemId != Guid.Empty &&
                    (newest == null || candidate.OpenedTimestamp > newest.OpenedTimestamp))
                {
                    newest = candidate;
                }
            }

            if (newest != null)
            {
                nativeItemId = newest.ItemId;
                return true;
            }
        }

        nativeItemId = Guid.Empty;
        return false;
    }

    internal void BindPlaySession(string? liveStreamId, string? playSessionId, Guid originalItemId, Guid nativeItemId)
    {
        if (string.IsNullOrWhiteSpace(liveStreamId) || !_activeStreamsByLiveId.TryGetValue(liveStreamId, out var current))
        {
            return;
        }

        var updated = current with
        {
            ItemId = nativeItemId != Guid.Empty ? nativeItemId : current.ItemId,
            OriginalItemId = originalItemId != Guid.Empty ? originalItemId : current.OriginalItemId,
            PlaySessionId = !string.IsNullOrWhiteSpace(playSessionId) ? playSessionId : current.PlaySessionId
        };
        _activeStreamsByLiveId[liveStreamId] = updated;
        if (!string.IsNullOrWhiteSpace(updated.PlaySessionId))
        {
            _liveIdByPlaySession[updated.PlaySessionId] = liveStreamId;
        }
    }

    internal bool TryResolveActiveStream(
        Guid requestedItemId,
        string? playSessionId,
        string? mediaSourceId,
        bool allowSessionlessLookup,
        out ActiveStreamHandle handle)
    {
        if (!string.IsNullOrWhiteSpace(playSessionId) &&
            _liveIdByPlaySession.TryGetValue(playSessionId, out var bySessionLiveId) &&
            _activeStreamsByLiveId.TryGetValue(bySessionLiveId, out var bySession) &&
            (bySession.ItemId == requestedItemId || bySession.OriginalItemId == requestedItemId) &&
            (string.IsNullOrWhiteSpace(mediaSourceId) ||
             bySession.SourceId.Equals(mediaSourceId, StringComparison.OrdinalIgnoreCase)))
        {
            handle = bySession;
            return true;
        }

        if (allowSessionlessLookup && !string.IsNullOrWhiteSpace(mediaSourceId))
        {
            ActiveStreamHandle? newest = null;
            foreach (var candidate in _activeStreamsByLiveId.Values)
            {
                if ((candidate.ItemId == requestedItemId || candidate.OriginalItemId == requestedItemId) &&
                    candidate.SourceId.Equals(mediaSourceId, StringComparison.OrdinalIgnoreCase) &&
                    (newest == null || candidate.OpenedTimestamp > newest.OpenedTimestamp))
                {
                    newest = candidate;
                }
            }

            if (newest != null)
            {
                handle = newest;
                return true;
            }
        }

        handle = null!;
        return false;
    }

    private void RegisterActiveStream(Guid itemId, MediaSourceInfo source, string? displayFilename)
    {
        var handle = new ActiveStreamHandle(
            itemId,
            itemId,
            source.Id,
            source.LiveStreamId,
            PlaySessionId: null,
            displayFilename,
            System.Diagnostics.Stopwatch.GetTimestamp());
        _activeStreamsByLiveId[source.LiveStreamId] = handle;
    }

    private void UnregisterActiveStream(string liveStreamId)
    {
        if (_activeStreamsByLiveId.TryRemove(liveStreamId, out var removed) &&
            !string.IsNullOrWhiteSpace(removed.PlaySessionId))
        {
            _liveIdByPlaySession.TryRemove(new KeyValuePair<string, string>(removed.PlaySessionId, liveStreamId));
        }
    }

    public bool IsMediarowItem(BaseItem item) => ReadMarker(item) != null;

    private sealed record CachedMarker(DateTime LastWriteUtc, long Length, string? Marker);

    private string? ReadMarker(BaseItem item)
    {
        var path = item.Path;
        if (path?.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) != true)
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            var lastWriteUtc = info.LastWriteTimeUtc;
            var length = info.Length;
            var cacheKey = "mediarow-marker:" + path;
            if (_cache != null &&
                _cache.TryGetValue<CachedMarker>(cacheKey, out var cached) &&
                cached != null &&
                cached.LastWriteUtc == lastWriteUtc &&
                cached.Length == length)
            {
                return cached.Marker;
            }

            var raw = File.ReadAllText(path).Trim();
            var marker = StrmMarker.IsMarker(raw) ? raw : null;
            _cache?.Set(cacheKey, new CachedMarker(lastWriteUtc, length, marker), new MemoryCacheEntryOptions
            {
                SlidingExpiration = TimeSpan.FromMinutes(2),
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10)
            });
            return marker;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[Mediarow] Cannot read stream marker for item {Id} ({ErrorType})", item.Id, ex.GetType().Name);
            return null;
        }
    }

    public Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_httpContextAccessor?.HttpContext?.Features.Get<PlaybackSources>() is { } prepared && prepared.ItemId == item.Id)
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>(prepared.Sources);
        }

        return GetMediaSourcesAsync(item, false, cancellationToken);
    }

    /// <summary>
    /// Lists the AIOStreams sources of a title. <paramref name="forceRefresh"/> bypasses the cached addon response
    /// (Refresh Sources); source ids stay stable because they identify the file rather than its signed URL.
    /// </summary>
    public async Task<IEnumerable<MediaSourceInfo>> GetMediaSourcesAsync(BaseItem item, bool forceRefresh, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetStreamTitle(item) is not { } title)
        {
            return [];
        }

        var resolution = await _resolver.ResolveAsync(item.Id, title, PreferredSourceLanguages(item), forceRefresh, cancellationToken).ConfigureAwait(false);
        var sources = new MediaSourceInfo[resolution.Candidates.Count];
        for (var i = 0; i < sources.Length; i++)
        {
            sources[i] = CreateSource(item, title, resolution.Candidates[i]);
        }

        _logger.LogDebug("[Mediarow] Found {Count} playable AIOStreams candidates for item {Id}{Refreshed}",
            sources.Length, item.Id, resolution.Refreshed ? " (refreshed)" : string.Empty);
        return sources;
    }

    /// <summary>Finds one source, refreshing the addon response once when the id is no longer listed.</summary>
    public async Task<MediaSourceInfo?> FindSourceAsync(BaseItem item, string sourceId, CancellationToken cancellationToken)
    {
        if (GetStreamTitle(item) is not { } title)
        {
            return null;
        }

        var (_, candidate) = await _resolver.FindAsync(item.Id, title, PreferredSourceLanguages(item), sourceId, cancellationToken).ConfigureAwait(false);
        return candidate == null ? null : CreateSource(item, title, candidate);
    }

    private StreamTitle? GetStreamTitle(BaseItem item)
    {
        if (Config.StreamProvider != StreamProvider.AIOStreams || !_client.IsConfigured ||
            item is not (Movie or Episode) || ReadMarker(item) is not { } marker)
        {
            return null;
        }

        if (!Config.ShowUnreleasedStreams && item.PremiereDate > DateTime.UtcNow)
        {
            return null;
        }

        var imdbId = item is Episode episode
            ? _libraryManager.GetItemById(episode.SeriesId)?.GetProviderId("Imdb")
            : item.GetProviderId("Imdb");
        if (string.IsNullOrWhiteSpace(imdbId))
        {
            _logger.LogWarning("[Mediarow] Missing movie/series IMDb ID for playback item {Id}", item.Id);
            throw new InvalidOperationException("The title requires a movie or series IMDb ID for AIOStreams playback.");
        }

        if (item is Episode selectedEpisode)
        {
            var numbering = GetEpisodeNumbers(selectedEpisode, marker);
            return new StreamTitle(imdbId, numbering.Season, numbering.Episode);
        }

        return new StreamTitle(imdbId);
    }

    private IReadOnlyList<string> PreferredSourceLanguages(BaseItem item) =>
        CurrentLanguagePreference(item)?.SourceLanguages(GetInheritedOriginalLanguage(item)) ?? [];

    private string? GetInheritedOriginalLanguage(BaseItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.OriginalLanguage))
        {
            return item.OriginalLanguage;
        }

        if (item is Episode episode && episode.SeriesId != Guid.Empty)
        {
            return _libraryManager.GetItemById(episode.SeriesId)?.OriginalLanguage;
        }

        return null;
    }

    private sealed record PendingRelay(Guid ItemId, StreamTitle Title, StreamCandidate Candidate);

    private MediaSourceInfo CreateSource(BaseItem item, StreamTitle title, StreamCandidate candidate, bool registerRelay = false)
    {
        _itemCache.StoreAIOStreamsMapping(candidate.SourceId, item.Id, candidate.Url, candidate.Filename);
        // Relayed sources can be re-resolved mid-playback when their signed link expires.
        // Only register a relay ticket eagerly when opening/probing; unselected list items stay unregistered.
        var relayed = candidate.Headers.Count > 0 || Config.EnableStreamRecovery;
        var source = new MediaSourceInfo
        {
            Id = candidate.SourceId,
            Name = candidate.DisplayName,
            Size = candidate.Size,
            Path = registerRelay && relayed
                ? _relay.Register(candidate.Url, candidate.Headers, candidate.Container == "hls", new StreamRecoveryKey(item.Id, title, candidate.StableKey), playId: PlaybackTrace.Recall(item.Id))
                : candidate.Url,
            Protocol = MediaProtocol.Http,
            Type = MediaSourceType.Default,
            Container = candidate.Container,
            RequiredHttpHeaders = [],
            IsRemote = true,
            VideoType = VideoType.VideoFile,
            SupportsDirectPlay = false,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            SupportsProbing = true,
            RequiresOpening = true,
            OpenToken = $"{item.Id:N}_{candidate.SourceId}",
            RequiresClosing = true,
            RunTimeTicks = item.RunTimeTicks,
            MediaStreams = []
        };
        if (!registerRelay && relayed)
        {
            _pendingRelays.AddOrUpdate(source, new PendingRelay(item.Id, title, candidate));
        }

        return source;
    }

    private void EnsureRelayRegistered(MediaSourceInfo source)
    {
        if (_pendingRelays.TryGetValue(source, out var pending))
        {
            _pendingRelays.Remove(source);
            if (!source.Path.StartsWith(_relay.BaseUrl + "/Mediarow/AIOStreams/Source/", StringComparison.OrdinalIgnoreCase))
            {
                source.Path = _relay.Register(
                    pending.Candidate.Url,
                    pending.Candidate.Headers,
                    pending.Candidate.Container == "hls",
                    new StreamRecoveryKey(pending.ItemId, pending.Title, pending.Candidate.StableKey),
                    playId: PlaybackTrace.Recall(pending.ItemId));
            }
        }
    }

    public static (int Season, int Episode) GetEpisodeNumbers(Episode episode, string marker)
    {
        int? season = episode.ParentIndexNumber;
        int? number = episode.IndexNumber;
        var query = marker.Split('?', 2).ElementAtOrDefault(1);
        if (query != null)
        {
            var parameters = query.Split('&').Select(part => part.Split('=', 2))
                .Where(parts => parts.Length == 2).ToDictionary(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase);
            if (parameters.TryGetValue("stremioS", out var mappedSeason) || parameters.ContainsKey("stremioE"))
            {
                if (!int.TryParse(mappedSeason, NumberStyles.None, CultureInfo.InvariantCulture, out var valueSeason) ||
                    !parameters.TryGetValue("stremioE", out var mappedEpisode) ||
                    !int.TryParse(mappedEpisode, NumberStyles.None, CultureInfo.InvariantCulture, out var valueEpisode))
                {
                    throw new InvalidOperationException("The episode has an invalid Stremio numbering mapping.");
                }

                season = valueSeason;
                number = valueEpisode;
            }
        }

        if (!season.HasValue || season < 0 || !number.HasValue || number < 1)
        {
            throw new InvalidOperationException("The episode requires valid season and episode numbers.");
        }

        return (season.Value, number.Value);
    }

    public async Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parts = openToken.Split('_');
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var itemId))
        {
            throw new ArgumentException("Invalid AIOStreams source token.", nameof(openToken));
        }

        var item = _libraryManager.GetItemById(itemId) ?? throw new InvalidOperationException("The playback item is no longer available.");
        var openStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var playId = PlaybackTrace.ForRequest(_httpContextAccessor?.HttpContext, itemId);
        try
        {
            return await OpenMediaSourceCoreAsync(item, itemId, parts[1], playId, openStarted, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("[Mediarow] Play {PlayId}: opening AIOStreams source for item {ItemId} cancelled by the client after {Elapsed:F2} ms",
                playId, itemId, System.Diagnostics.Stopwatch.GetElapsedTime(openStarted).TotalMilliseconds);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("[Mediarow] Play {PlayId}: opening AIOStreams source for item {ItemId} failed after {Elapsed:F2} ms ({ErrorType})",
                playId, itemId, System.Diagnostics.Stopwatch.GetElapsedTime(openStarted).TotalMilliseconds, ex.GetType().Name);
            throw;
        }
    }

    private async Task<ILiveStream> OpenMediaSourceCoreAsync(BaseItem item, Guid itemId, string requestedSourceId, string playId, long openStarted, CancellationToken cancellationToken)
    {
        var parts = new[] { itemId.ToString("N"), requestedSourceId };
        var title = GetStreamTitle(item) ?? throw new InvalidOperationException("AIOStreams playback is not available for this title.");
        var prepared = _httpContextAccessor?.HttpContext?.Features.Get<PlaybackSources>();
        var preflight = prepared?.ItemId == itemId ? Interlocked.Exchange(ref prepared.Probe, null) : null;
        var preflightReused = false;
        // Probe the selected file; expired links are refreshed and broken ones fall back to the next candidate.
        StreamOpenResult<(MediaSourceInfo Source, MediaInfo Info)> opened;
        try
        {
            opened = await _resolver.OpenAsync(
                item.Id,
                title,
                PreferredSourceLanguages(item),
                parts[1],
                async (candidate, token) =>
                {
                    if (preflight?.SourceId == candidate.SourceId)
                    {
                        var reused = preflight;
                        preflight = null; // Recovery can probe this same file again if the first attempt failed.
                        var hasReusableRelay = !string.IsNullOrEmpty(reused.RelayPath) &&
                            reused.RelayPath.StartsWith(_relay.BaseUrl + "/Mediarow/AIOStreams/Source/", StringComparison.OrdinalIgnoreCase);
                        var candidateSource = CreateSource(item, title, candidate, registerRelay: !hasReusableRelay);
                        if (hasReusableRelay)
                        {
                            candidateSource.Path = reused.RelayPath!;
                        }

                        preflightReused = true;
                        try
                        {
                            return (Source: candidateSource, Info: await reused.Result.WaitAsync(token).ConfigureAwait(false));
                        }
                        catch
                        {
                            _relay.RevokeUrl(candidateSource.Path);
                            throw;
                        }
                    }

                    var freshSource = CreateSource(item, title, candidate, registerRelay: true);
                    try
                    {
                        return (Source: freshSource, Info: await ProbeAsync(freshSource, token).ConfigureAwait(false));
                    }
                    catch
                    {
                        _relay.RevokeUrl(freshSource.Path);
                        throw;
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (preflight?.RelayPath != null)
            {
                _relay.RevokeUrl(preflight.RelayPath);
            }
        }
        var (source, info) = opened.Value;
        if (opened.UsedFallback(parts[1]))
        {
            _logger.LogWarning("[Mediarow] Requested source {Requested} could not be opened; playing fallback {SourceId}", parts[1], source.Id);
        }

        source.MediaStreams = info.MediaStreams;
        source.AnalyzeDurationMs = 3000;
        source.MediaAttachments = info.MediaAttachments;
        if (!string.IsNullOrWhiteSpace(info.Container))
        {
            source.Container = info.Container;
        }
        source.Formats = info.Formats;
        source.Bitrate = info.Bitrate;
        source.Size = info.Size ?? source.Size;
        source.RunTimeTicks = info.RunTimeTicks ?? source.RunTimeTicks;
        if (source.RunTimeTicks > 0 && item.RunTimeTicks != source.RunTimeTicks)
        {
            item.RunTimeTicks = source.RunTimeTicks;
            _ = PersistRuntimeAsync(item);
        }
        source.DefaultAudioStreamIndex = info.MediaStreams.FirstOrDefault(stream => stream.Type == MediaStreamType.Audio)?.Index;
        var defaultSub = info.MediaStreams.FirstOrDefault(stream => stream.Type == MediaStreamType.Subtitle && (stream.IsDefault || stream.IsForced));
        if (defaultSub != null)
        {
            source.DefaultSubtitleStreamIndex = defaultSub.Index;
        }
        if (CurrentLanguagePreference(item) is { } preference)
        {
            var selection = TrackLanguageSelector.Select(source.MediaStreams, preference, GetInheritedOriginalLanguage(item));
            if (selection.AudioStreamIndex is { } audioIndex)
            {
                PreferAudio(source, source.MediaStreams.First(stream => stream.Index == audioIndex));
            }
            if (selection.SubtitleStreamIndex is { } subtitleIndex)
            {
                source.DefaultSubtitleStreamIndex = subtitleIndex;
            }
        }
        // Allow Direct Play for non-HLS streams even when relayed through Mediarow's loopback recovery
        // proxy: Jellyfin's /Videos/{id}/stream?static=true proxies MediaProtocol.Http sources server-side
        // with full Range support, while AioStreamsPlaybackFilter rewrites the client-facing response DTO
        // so native clients (Android, Android TV, Jellyfin Media Player) route through /Videos/{id}/stream
        // instead of trying to open 127.0.0.1 directly or forcing HLS transcoding.
        source.SupportsDirectPlay = !IsManifestContainer(source.Container, source.Path);
        source.RequiresOpening = false;
        source.LiveStreamId = Guid.NewGuid().ToString("N");
        RegisterActiveStream(itemId, source, opened.Candidate.Filename);
        _logger.LogInformation("[Mediarow] Probed selected AIOStreams source {SourceId}: {Count} tracks", source.Id, source.MediaStreams.Count);
        _logger.LogDebug("[Mediarow] Play {PlayId}: opened AIOStreams source {SourceId} for item {ItemId} in {Elapsed:F2} ms (preflightReused={Preflight}, fallback={Fallback}, relay={Relay})",
            playId, source.Id, itemId, System.Diagnostics.Stopwatch.GetElapsedTime(openStarted).TotalMilliseconds,
            preflightReused, opened.UsedFallback(parts[1]), IsRelayUrl(source.Path));
        return new RemoteStream(source, _relay, UnregisterActiveStream);
    }

    private async Task PersistRuntimeAsync(BaseItem item)
    {
        try
        {
            await _libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[Mediarow] Background runtime update skipped for {ItemId} ({ErrorType})", item.Id, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Marks the original-language audio track as the default. Jellyfin re-selects the audio track after
    /// opening a stream and honours the default flag when "Play default audio track" is enabled.
    /// </summary>
    public static void PreferOriginalAudio(MediaSourceInfo source, string? originalLanguage)
    {
        var original = StreamLanguageDetector.FindOriginalAudio(source.MediaStreams, originalLanguage);
        if (original != null)
        {
            PreferAudio(source, original);
        }
    }

    private static void PreferAudio(MediaSourceInfo source, MediaStream preferred)
    {
        foreach (var stream in source.MediaStreams.Where(stream => stream.Type == MediaStreamType.Audio))
        {
            stream.IsDefault = ReferenceEquals(stream, preferred);
        }

        source.DefaultAudioStreamIndex = preferred.Index;
    }

    /// <summary>
    /// Returns the probed tracks of a source, sharing the cached probe used when the stream opens.
    /// </summary>
    public async Task<IReadOnlyList<MediaStream>> GetProbedStreamsAsync(MediaSourceInfo source, CancellationToken cancellationToken)
    {
        EnsureRelayRegistered(source);
        var relayPath = source.Path.StartsWith(_relay.BaseUrl + "/Mediarow/AIOStreams/Source/", StringComparison.OrdinalIgnoreCase)
            ? source.Path
            : null;
        var probe = ProbeAsync(source, cancellationToken);
        var prepared = _httpContextAccessor?.HttpContext?.Features.Get<PlaybackSources>();
        if (prepared?.Sources.Contains(source) == true)
        {
            Volatile.Write(ref prepared.Probe, new PlaybackProbe(source.Id, probe, relayPath));
            return (await probe.ConfigureAwait(false)).MediaStreams;
        }

        try
        {
            return (await probe.ConfigureAwait(false)).MediaStreams;
        }
        finally
        {
            _relay.RevokeUrl(relayPath);
        }
    }

    // The requesting user's language preference; users without one get the global original-language option.
    private LanguagePreference? CurrentLanguagePreference(BaseItem item)
    {
        var userId = Guid.Empty;
        _httpContextAccessor?.HttpContext?.TryGetUserId(out userId);
        return TrackLanguageSelector.Resolve(Config, userId, item, useGlobalFallback: true);
    }

    /// <summary>
    /// Starts probing a source in the background so pressing Play does not wait for ffprobe.
    /// </summary>
    public void WarmProbe(MediaSourceInfo? source)
    {
        if (_encoder == null || source == null || _cache.TryGetValue(ProbeCacheKey(source.Id), out _) ||
            _probes.ContainsKey(source.Id) || _probes.Count >= MaxBackgroundProbes)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            string? temporaryRelayPath = null;
            try
            {
                // Register a temporary relay ticket solely for probing and revoke it once cached so detail-page
                // warm-ups never leak unrevoked tickets (or HLS child tickets) into IMemoryCache.
                var hadRelay = source.Path.StartsWith(_relay.BaseUrl + "/Mediarow/AIOStreams/Source/", StringComparison.OrdinalIgnoreCase);
                EnsureRelayRegistered(source);
                if (!hadRelay && source.Path.StartsWith(_relay.BaseUrl + "/Mediarow/AIOStreams/Source/", StringComparison.OrdinalIgnoreCase))
                {
                    temporaryRelayPath = source.Path;
                }

                await ProbeAsync(source, CancellationToken.None).ConfigureAwait(false);
                _logger.LogDebug("[Mediarow] Pre-probed AIOStreams source {SourceId}", source.Id);
            }
            catch (Exception ex)
            {
                _logger.LogDebug("[Mediarow] Background probe skipped for {SourceId} ({ErrorType})", source.Id, ex.GetType().Name);
            }
            finally
            {
                if (temporaryRelayPath != null)
                {
                    _relay.RevokeUrl(temporaryRelayPath);
                }
            }
        });
    }

    private static string ProbeCacheKey(string sourceId) => $"aiostreams-probe:{sourceId}";

    private async Task<MediaInfo> ProbeAsync(MediaSourceInfo source, CancellationToken cancellationToken)
    {
        var cacheKey = ProbeCacheKey(source.Id);
        if (_cache.TryGetValue<byte[]>(cacheKey, out var cached) && cached != null)
        {
            return JsonSerializer.Deserialize<MediaInfo>(cached)!;
        }

        EnsureRelayRegistered(source);

        // One shared probe per source: a background warm-up and a Play click reuse the same ffprobe run.
        Lazy<Task<byte[]>>? created = null;
        created = new Lazy<Task<byte[]>>(
            () => RunProbeAsync(source, cacheKey, created!),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var probe = _probes.GetOrAdd(source.Id, created);
        var result = await probe.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<MediaInfo>(result)!;
    }

    private async Task<byte[]> RunProbeAsync(MediaSourceInfo source, string cacheKey, Lazy<Task<byte[]>> entry)
    {
        try
        {
            if (_cache.TryGetValue<byte[]>(cacheKey, out var cached) && cached != null)
            {
                return cached;
            }

            var timeoutMs = Math.Clamp(Config.AioStreamsProbeTimeoutMs, 1000, 30000);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            // Server defaults can analyze minutes of a large remote file before returning metadata.
            source.AnalyzeDurationMs = 3000;
            MediaInfo info;
            try
            {
                info = await _encoder.GetMediaInfo(new MediaInfoRequest
                {
                    MediaSource = source,
                    MediaType = DlnaProfileType.Video,
                    ExtractChapters = false
                }, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw new HttpRequestException("The selected stream did not respond within the configured probe timeout. Select another version or retry.");
            }

            if (info?.MediaStreams?.Any(stream => stream.Type == MediaStreamType.Video) != true)
            {
                throw new InvalidOperationException("The selected stream could not be probed as a video.");
            }

            // Stable source IDs identify the file across signed URL renewals.
            var snapshot = JsonSerializer.SerializeToUtf8Bytes(info);
            _cache.Set(cacheKey, snapshot, TimeSpan.FromHours(6));
            _logger.LogDebug("[Mediarow] Probed AIOStreams source {SourceId} in {Elapsed:F2} ms",
                source.Id, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return snapshot;
        }
        finally
        {
            _probes.TryRemove(new KeyValuePair<string, Lazy<Task<byte[]>>>(source.Id, entry));
        }
    }

    private sealed class RemoteStream(MediaSourceInfo source, AioStreamsHttpRelay relay, Action<string> onClosed) : ILiveStream
    {
        public int ConsumerCount { get; set; } = 1;
        public string OriginalStreamId { get; set; } = source.Id;
        public string TunerHostId => string.Empty;
        public bool EnableStreamSharing => false;
        public MediaSourceInfo MediaSource { get; set; } = source;
        public string UniqueId { get; } = source.LiveStreamId;
        public Task Open(CancellationToken openCancellationToken) => Task.CompletedTask;
        public Task Close()
        {
            onClosed(UniqueId);
            relay.RevokeUrl(MediaSource.Path);
            return Task.CompletedTask;
        }
        public Stream GetStream() => throw new NotSupportedException("Jellyfin reads the remote HTTP media source.");
        public void Dispose() { }
    }
}
