using System.Collections.Concurrent;
using System.Diagnostics;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>Materializes one selected catalog title before native Jellyfin playback.</summary>
public sealed class PlaybackItemResolver(
    SearchResultFactory factory, PersistenceService persistence, ILibraryManager libraryManager, DynamicItemCache itemCache,
    ILogger<PlaybackItemResolver>? logger = null)
{
    private readonly ConcurrentDictionary<string, Lazy<Task<BaseItem?>>> _inFlight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _libraryImportLock = new(1, 1);

    internal TimeSpan PollTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    public async Task<BaseItem?> ResolveAsync(
        BaseItemDto item,
        CancellationToken cancellationToken,
        bool alreadyEnriched = false,
        BaseItem? knownExisting = null,
        bool existingChecked = false)
    {
        if (item.Type is not (BaseItemKind.Movie or BaseItemKind.Series))
        {
            throw new ArgumentException("Select a movie or series to create a playback item.", nameof(item));
        }

        var resolveStarted = Stopwatch.GetTimestamp();
        var existing = existingChecked ? knownExisting : persistence.FindExistingLibraryItem(item);
        if (existing != null)
        {
            var ready = GetReadyExistingItem(existing, item);
            if (ready != null)
            {
                logger?.LogDebug("[Mediarow] Resolved playback item {Type} {ItemId} (warm) in {Elapsed:F2} ms",
                    item.Type, item.Id, Stopwatch.GetElapsedTime(resolveStarted).TotalMilliseconds);
                return ready;
            }

            if (string.IsNullOrEmpty(existing.Path) || !Directory.Exists(existing.Path))
            {
                return null;
            }

            return await CoalesceAsync(item, () => RecoverOrWaitForExistingSeriesAsync(item), cancellationToken).ConfigureAwait(false);
        }

        var config = MediarowPlugin.Instance?.Configuration ?? new PluginConfiguration();
        var subfolder = item.Type == BaseItemKind.Movie ? "movies" : MediarowService.IsAnime(item) ? "anime" : "tv";
        string libraryPath = config.GetPersistencePath(subfolder);
        if (!config.EnablePersistence || !Path.IsPathFullyQualified(libraryPath) || !config.TriggerLibraryScan)
        {
            throw new InvalidOperationException("Enable persistence and automatic library scanning, and set an absolute Movies/Series/Anime path in Mediarow settings.");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.GetFullPath(libraryPath);
        bool ContainsRoot(string location)
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
            return root.Equals(path, comparison) || root.StartsWith(path + Path.DirectorySeparatorChar, comparison);
        }
        if (!libraryManager.GetVirtualFolders().Any(folder => folder.Locations.Any(ContainsRoot)))
        {
            throw new InvalidOperationException($"Add the configured {subfolder} path '{libraryPath}' as a Jellyfin library before opening this title.");
        }

        return await CoalesceAsync(item, () => ResolveColdAsync(item, alreadyEnriched), cancellationToken).ConfigureAwait(false);
    }

    private async Task<BaseItem?> CoalesceAsync(BaseItemDto item, Func<Task<BaseItem?>> work, CancellationToken cancellationToken)
    {
        var key = BuildTitleKey(item);
        Lazy<Task<BaseItem?>> created = null!;
        created = new Lazy<Task<BaseItem?>>(() => RunAndEvictAsync(key, work), LazyThreadSafetyMode.ExecutionAndPublication);
        var entry = _inFlight.GetOrAdd(key, created);
        if (ReferenceEquals(entry, created))
        {
            return await entry.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        // Another request is already preparing this title; record how long this caller waited on it.
        var joined = Stopwatch.GetTimestamp();
        var shared = await entry.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        logger?.LogDebug("[Mediarow] Joined in-flight preparation of {Type} {ItemId}; waited {Wait:F2} ms",
            item.Type, item.Id, Stopwatch.GetElapsedTime(joined).TotalMilliseconds);
        return shared;

        async Task<BaseItem?> RunAndEvictAsync(string titleKey, Func<Task<BaseItem?>> action)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            finally
            {
                _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<BaseItem?>>>(titleKey, created));
            }
        }
    }

    internal static string BuildTitleKey(BaseItemDto item)
    {
        var providerIds = item.ProviderIds;
        if (providerIds != null)
        {
            foreach (var provider in new[] { "Imdb", "Tvdb", "Tmdb", "AniList" })
            {
                if (providerIds.TryGetValue(provider, out var value) && !string.IsNullOrWhiteSpace(value))
                {
                    return $"{item.Type}:{provider}:{value.Trim().ToLowerInvariant()}";
                }
            }
        }

        return $"{item.Type}:id:{item.Id:N}";
    }

    private async Task<BaseItem?> ResolveColdAsync(BaseItemDto item, bool alreadyEnriched)
    {
        var started = Stopwatch.GetTimestamp();
        var existing = persistence.FindExistingLibraryItem(item);
        bool directImported = false;
        if (existing != null)
        {
            var ready = GetReadyExistingItem(existing, item);
            if (ready != null)
            {
                return ready;
            }

            if (string.IsNullOrEmpty(existing.Path) || !Directory.Exists(existing.Path))
            {
                return null;
            }

            if (HasStreamFiles(existing.Path))
            {
                directImported = await AddToLibrarySerializedAsync(existing.Path, BaseItemKind.Series, item).ConfigureAwait(false);
            }
        }
        else
        {
            var enriching = Stopwatch.GetTimestamp();
            var hasCachedEpisodes = item.Type == BaseItemKind.Series && itemCache.GetEpisodesForSeries(item.Id) is { Count: > 0 };
            if (!alreadyEnriched || (item.Type == BaseItemKind.Series && !hasCachedEpisodes))
            {
                item = item.Type == BaseItemKind.Movie
                    ? await factory.EnrichMovieDtoAsync(item, CancellationToken.None).ConfigureAwait(false)
                    : await factory.EnrichSeriesDtoAsync(item, CancellationToken.None).ConfigureAwait(false);
            }

            var enriched = Stopwatch.GetTimestamp();
            var created = item.Type == BaseItemKind.Movie
                ? await persistence.PersistMovieAsync(item, skipExistingCheck: true, CancellationToken.None).ConfigureAwait(false)
                : await persistence.PersistSeriesAsync(item, skipExistingCheck: true, CancellationToken.None).ConfigureAwait(false);
            if (created == null)
            {
                return persistence.FindExistingLibraryItem(item)
                    ?? throw new InvalidOperationException("The title could not be created. Check its release date, provider IDs, and available episodes.");
            }

            directImported = await AddToLibrarySerializedAsync(created, item.Type, item).ConfigureAwait(false);
            logger?.LogDebug("[Mediarow] Prepared virtual {Type} {ItemId}: lookup {Lookup:F2} ms, metadata {Metadata:F2} ms, write+import {Import:F2} ms (direct={Direct})",
                item.Type, item.Id, Stopwatch.GetElapsedTime(started, enriching).TotalMilliseconds,
                Stopwatch.GetElapsedTime(enriching, enriched).TotalMilliseconds, Stopwatch.GetElapsedTime(enriched).TotalMilliseconds,
                directImported);
        }

        return await WaitForIndexedItemAsync(item, directImported, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<bool> AddToLibrarySerializedAsync(string createdPath, BaseItemKind type, BaseItemDto source)
    {
        var waiting = Stopwatch.GetTimestamp();
        await _libraryImportLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        var acquired = Stopwatch.GetTimestamp();
        var direct = false;
        try
        {
            direct = await persistence.AddToLibraryAsync(createdPath, type, source).ConfigureAwait(false);
            return direct;
        }
        finally
        {
            _libraryImportLock.Release();
            logger?.LogDebug("[Mediarow] Library import of {Type} {ItemId}: lock wait {LockWait:F2} ms, import {Import:F2} ms (direct={Direct})",
                type, source.Id, Stopwatch.GetElapsedTime(waiting, acquired).TotalMilliseconds,
                Stopwatch.GetElapsedTime(acquired).TotalMilliseconds, direct);
        }
    }

    private async Task<BaseItem?> RecoverOrWaitForExistingSeriesAsync(BaseItemDto item)
    {
        var existing = persistence.FindExistingLibraryItem(item);
        if (existing == null)
        {
            return null;
        }

        var ready = GetReadyExistingItem(existing, item);
        if (ready != null)
        {
            return ready;
        }

        bool directImported = false;
        if (existing is Series && !string.IsNullOrEmpty(existing.Path) && HasStreamFiles(existing.Path))
        {
            directImported = await AddToLibrarySerializedAsync(existing.Path, BaseItemKind.Series, item).ConfigureAwait(false);
        }

        return await WaitForIndexedItemAsync(item, directImported, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<BaseItem?> WaitForIndexedItemAsync(BaseItemDto item, bool directImported, CancellationToken cancellationToken)
    {
        // Series are imported with all episodes at once; after a scan fallback, return once the first season is in.
        var firstSeason = item.Type == BaseItemKind.Series ? persistence.GetFirstSeasonFileCount(item) : null;
        Dictionary<(int Season, int Episode), BaseItemDto>? episodeLookup = null;
        if (item.Type == BaseItemKind.Series && itemCache.GetEpisodesForSeries(item.Id) is { Count: > 0 } cachedEpisodes)
        {
            episodeLookup = new Dictionary<(int, int), BaseItemDto>(cachedEpisodes.Count);
            foreach (var candidate in cachedEpisodes)
            {
                if (candidate.ParentIndexNumber is int s && candidate.IndexNumber is int e)
                {
                    episodeLookup.TryAdd((s, e), candidate);
                }
            }
        }

        var waitStarted = Stopwatch.GetTimestamp();
        var polls = 0;
        var deadline = DateTime.UtcNow + PollTimeout;
        while (DateTime.UtcNow < deadline)
        {
            polls++;
            var existing = persistence.FindExistingLibraryItem(item);
            if (existing != null)
            {
                if (existing is Series)
                {
                    var episodes = libraryManager.GetItemsResult(new InternalItemsQuery
                    {
                        ParentId = existing.Id, Recursive = true, IncludeItemTypes = [BaseItemKind.Episode]
                    }).Items;
                    var firstSeasonReady = firstSeason is not { } expected ||
                        episodes.Count(episode => episode is Episode e && e.ParentIndexNumber == expected.Season) >= expected.EpisodeCount;
                    var nearDeadline = deadline - DateTime.UtcNow < TimeSpan.FromSeconds(5);
                    if (episodes.Count == 0 || (!firstSeasonReady && !nearDeadline))
                    {
                        await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    // Directly imported episodes already carry the catalog metadata; only scanned/mismatched ones need updates.
                    if (episodeLookup != null)
                    {
                        foreach (var episode in episodes.OfType<Episode>())
                        {
                            if (episode.ParentIndexNumber is int s && episode.IndexNumber is int e &&
                                episodeLookup.TryGetValue((s, e), out var metadata) &&
                                !string.Equals(episode.Name, metadata.Name, StringComparison.Ordinal))
                            {
                                await persistence.ApplyCatalogMetadataAsync(episode, metadata, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                }

                if (!directImported || NeedsCatalogMetadataUpdate(existing, item))
                {
                    await persistence.ApplyCatalogMetadataAsync(existing, item, cancellationToken).ConfigureAwait(false);
                }

                logger?.LogDebug("[Mediarow] Indexed {Type} {ItemId} after {Polls} check(s) in {Elapsed:F2} ms (outcome=found, direct={Direct})",
                    item.Type, item.Id, polls, Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds, directImported);
                return existing;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        logger?.LogWarning("[Mediarow] Waiting for {Type} {ItemId} to be indexed timed out after {Polls} check(s) in {Elapsed:F2} ms (outcome=timeout, direct={Direct})",
            item.Type, item.Id, polls, Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds, directImported);
        return null;
    }

    private static bool NeedsCatalogMetadataUpdate(BaseItem existing, BaseItemDto source)
    {
        if (!string.IsNullOrEmpty(source.Name) && !string.Equals(existing.Name, source.Name, StringComparison.Ordinal))
        {
            return true;
        }

        if (source.ProviderIds != null)
        {
            foreach (var key in new[] { "Imdb", "Tmdb", "Tvdb", "AniList" })
            {
                if (source.ProviderIds.TryGetValue(key, out var expected) &&
                    !string.IsNullOrWhiteSpace(expected) &&
                    !string.Equals(existing.ProviderIds?.GetValueOrDefault(key), expected, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasStreamFiles(string seriesPath)
    {
        try
        {
            return Directory.Exists(seriesPath) &&
                Directory.EnumerateFiles(seriesPath, "*.strm", SearchOption.AllDirectories).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private BaseItem? GetReadyExistingItem(BaseItem existing, BaseItemDto item)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (existing is Series && string.Equals(existing.Path, persistence.GetSeriesFolderPath(item), comparison) &&
            libraryManager.GetItemsResult(new InternalItemsQuery
            {
                ParentId = existing.Id, Recursive = true, IncludeItemTypes = [BaseItemKind.Episode], Limit = 1
            }).Items.Count == 0)
        {
            return null;
        }
        return existing;
    }
}
