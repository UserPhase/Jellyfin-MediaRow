using System.Text.RegularExpressions;
using System.Xml.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Service for persisting dynamic items as .strm files in the filesystem.
/// </summary>
public class PersistenceService
{
    private readonly ILibraryManager _libraryManager;
    private readonly DynamicItemCache _itemCache;
    private readonly ILogger<PersistenceService> _logger;
    private readonly IProviderManager? _providerManager;
    private readonly IFileSystem? _fileSystem;
    private readonly TemporaryItemActivity? _temporaryActivity;

    // Invalid filesystem characters and ASCII control characters (0x00-0x1F)
    private static readonly Regex InvalidCharsRegex = new(@"[\x00-\x1f<>:""/\\|?*]", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex WindowsReservedNameRegex = new(
        @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SeasonFolderRegex = new(@"^Season (\d+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private const int MaxTitleNameLength = 100;
    private const int MaxEpisodeNameLength = 80;
    private const int MaxProviderIdLength = 64;

    public PersistenceService(
        ILibraryManager libraryManager,
        DynamicItemCache itemCache,
        ILogger<PersistenceService> logger,
        IProviderManager? providerManager = null,
        IFileSystem? fileSystem = null,
        TemporaryItemActivity? temporaryActivity = null)
    {
        _libraryManager = libraryManager;
        _itemCache = itemCache;
        _logger = logger;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _temporaryActivity = temporaryActivity;
    }

    protected virtual PluginConfiguration Config => MediarowPlugin.Instance?.Configuration ?? new PluginConfiguration();

    private IDisposable? TrackUse(string? path)
    {
        var config = Config;
        var cleanupEnabled = config.CleanupUnsavedItems || config.CleanupWatchedMovies || config.CleanupCompletedSeries;
        var title = config.Enabled && cleanupEnabled ? TemporaryItemActivity.GetTitlePath(config, path) : null;
        return title == null ? null : _temporaryActivity?.BeginUse(title);
    }

    /// <summary>
    /// Persist a movie as a .strm file.
    /// </summary>
    /// <returns>The path to the created folder, or null if already exists or failed.</returns>
    public Task<string?> PersistMovieAsync(BaseItemDto movie, CancellationToken cancellationToken = default) =>
        PersistMovieAsync(movie, skipExistingCheck: false, cancellationToken);

    internal async Task<string?> PersistMovieAsync(BaseItemDto movie, bool skipExistingCheck, CancellationToken cancellationToken = default)
    {
        using var activity = TrackUse(GetMovieFilePath(movie));
        if (movie.Type != BaseItemKind.Movie)
        {
            _logger.LogDebug("[PersistenceService] Item is not a movie: {Name} ({Type})", movie.Name, movie.Type);
            return null;
        }

        // Check if already exists in library
        var imdbId = movie.ProviderIds?.GetValueOrDefault("Imdb");
        var tmdbId = movie.ProviderIds?.GetValueOrDefault("Tmdb");

        if (!skipExistingCheck && FindExistingLibraryItem(movie) != null)
        {
            _logger.LogDebug("[PersistenceService] Movie already exists in library: {Name} (IMDB: {ImdbId})", movie.Name, imdbId);
            return null;
        }

        // Check release date if CreateUnreleasedMedia is disabled
        if (!Config.CreateUnreleasedMedia)
        {
            var releaseDate = movie.PremiereDate;
            if (releaseDate == null || releaseDate > DateTime.UtcNow)
            {
                _logger.LogDebug("[PersistenceService] Movie not yet released, skipping: {Name} (Release: {Date})",
                    movie.Name, releaseDate?.ToString("yyyy-MM-dd") ?? "unknown");
                return null;
            }
        }

        ValidatePersistence(movie);

        // Build folder and file paths
        var moviesRoot = Config.GetPersistencePath("movies");
        var folderName = BuildTitleFolderName(movie);
        var folderPath = Path.Combine(moviesRoot, folderName);
        var filePath = GetMovieFilePath(movie);
        var nfoPath = Path.ChangeExtension(filePath, ".nfo");

        ValidateWriteTarget(moviesRoot, folderPath);
        ValidateWriteTarget(moviesRoot, filePath);
        ValidateWriteTarget(moviesRoot, nfoPath);
        EnsureSafeStrmOverwrite(filePath, parentDirectoryValidated: true);

        // Create folder
        Directory.CreateDirectory(folderPath);

        // Build .strm content with placeholder URL
        // The mediarow:// placeholder identifies the title; real streams are resolved at playback time
        var strmContent = $"{StrmMarker.Scheme}movie/{imdbId ?? tmdbId}";

        // Write .strm file
        await WriteFileAtomicallyAsync(filePath, strmContent, cancellationToken, parentDirectoryValidated: true);
        await WriteMetadataAsync(nfoPath, movie, "movie", cancellationToken, parentDirectoryValidated: true);

        _logger.LogInformation("[PersistenceService] Created movie: {Path}", filePath);
        return folderPath;
    }

    /// <summary>
    /// Persist a TV series with all its episodes as .strm files.
    /// </summary>
    /// <returns>The path to the created folder, or null if already exists or failed.</returns>
    public Task<string?> PersistSeriesAsync(BaseItemDto series, CancellationToken cancellationToken = default) =>
        PersistSeriesAsync(series, skipExistingCheck: false, cancellationToken);

    internal async Task<string?> PersistSeriesAsync(BaseItemDto series, bool skipExistingCheck, CancellationToken cancellationToken = default)
    {
        using var activity = TrackUse(GetSeriesFolderPath(series));
        if (series.Type != BaseItemKind.Series)
        {
            _logger.LogDebug("[PersistenceService] Item is not a series: {Name} ({Type})", series.Name, series.Type);
            return null;
        }

        // Check if already exists in library
        var imdbId = series.ProviderIds?.GetValueOrDefault("Imdb");
        var tvdbId = series.ProviderIds?.GetValueOrDefault("Tvdb");

        if (!skipExistingCheck && FindExistingLibraryItem(series) != null)
        {
            _logger.LogDebug("[PersistenceService] Series already exists in library: {Name} (IMDB: {ImdbId})", series.Name, imdbId);
            return null;
        }

        // Get episodes from cache
        var episodes = _itemCache.GetEpisodesForSeries(series.Id);
        if (episodes == null || episodes.Count == 0)
        {
            _logger.LogInformation("[PersistenceService] No episodes found for series: {Name}", series.Name);
            return null;
        }

        // Filter to only aired episodes if CreateUnreleasedMedia is disabled
        if (!Config.CreateUnreleasedMedia)
        {
            var now = DateTime.UtcNow;
            episodes = episodes
                .Where(e => e.PremiereDate.HasValue && e.PremiereDate.Value <= now)
                .ToList();

            if (episodes.Count == 0)
            {
                _logger.LogDebug("[PersistenceService] No aired episodes for series, skipping: {Name}", series.Name);
                return null;
            }

            _logger.LogDebug("[PersistenceService] Filtered to {Count} aired episodes for series: {Name}",
                episodes.Count, series.Name);
        }

        ValidatePersistence(series);

        // Build folder path
        var isAnime = MediarowService.IsAnime(series);
        var subFolder = isAnime ? "anime" : "tv";
        var libraryRoot = Config.GetPersistencePath(subFolder);
        var folderName = BuildTitleFolderName(series);
        var seriesPath = Path.Combine(libraryRoot, folderName);
        var tvshowNfoPath = Path.Combine(seriesPath, "tvshow.nfo");

        ValidateWriteTarget(libraryRoot, seriesPath);
        ValidateWriteTarget(libraryRoot, tvshowNfoPath);

        // Create series folder
        Directory.CreateDirectory(seriesPath);
        await WriteMetadataAsync(tvshowNfoPath, series, "tvshow", cancellationToken, parentDirectoryValidated: true);

        var seriesIdForUrl = imdbId ?? tvdbId;

        // Group episodes by season
        var episodesBySeason = episodes
            .Where(e => e.ParentIndexNumber.HasValue && e.IndexNumber.HasValue)
            .GroupBy(e => e.ParentIndexNumber!.Value)
            .OrderBy(g => g.Key);

        var seriesTitle = SanitizeFileName(series.Name ?? "Unknown", MaxTitleNameLength);
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellationToken
        };

        var persistedCount = 0;
        foreach (var seasonGroup in episodesBySeason)
        {
            var seasonNumber = seasonGroup.Key;
            var seasonFolder = $"Season {seasonNumber:D2}";
            var seasonPath = Path.Combine(seriesPath, seasonFolder);
            var seasonNfoPath = Path.Combine(seasonPath, "season.nfo");

            ValidateWriteTarget(libraryRoot, seasonPath);
            ValidateWriteTarget(libraryRoot, seasonNfoPath);

            Directory.CreateDirectory(seasonPath);
            await WriteSeasonMetadataAsync(seasonPath, seasonNumber, cancellationToken, parentDirectoryValidated: true);

            await Parallel.ForEachAsync(seasonGroup.OrderBy(e => e.IndexNumber), parallelOptions, async (episode, ct) =>
            {
                await PersistEpisodeAsync(
                    episode,
                    series,
                    libraryRoot,
                    seasonPath,
                    seasonNumber,
                    seriesIdForUrl!,
                    isAnime,
                    ct,
                    parentDirectoryValidated: true,
                    sanitizedSeriesTitle: seriesTitle).ConfigureAwait(false);
                Interlocked.Increment(ref persistedCount);
            }).ConfigureAwait(false);
        }

        _logger.LogInformation("[PersistenceService] Created series with {Count} episodes: {Path}",
            persistedCount, seriesPath);
        return seriesPath;
    }

    /// <summary>
    /// Adds newly persisted files to Jellyfin. Movies and series are imported directly (series with their whole
    /// episode tree), so their page opens without waiting for a full library scan; non-standard library layouts use a scan.
    /// </summary>
    /// <param name="source">The catalog title, whose cached episode metadata is applied to the imported episodes.</param>
    /// <returns><c>true</c> if direct in-memory import succeeded; <c>false</c> if deferred to a library scan or disabled.</returns>
    public async Task<bool> AddToLibraryAsync(string createdPath, BaseItemKind type, BaseItemDto? source = null)
    {
        using var activity = TrackUse(createdPath);
        if (!Config.TriggerLibraryScan)
        {
            _logger.LogDebug("[PersistenceService] Library scan disabled in config");
            return false;
        }

        if (type == BaseItemKind.Series)
        {
            var catalogEpisodes = source == null ? null : _itemCache.GetEpisodesForSeries(source.Id);
            if (await TryImportSeriesAsync(createdPath, catalogEpisodes).ConfigureAwait(false))
            {
                return true;
            }

            TriggerLibraryScan();
            if (_providerManager != null && _fileSystem != null)
            {
                _ = Task.Run(() => RefreshSeriesAfterScanAsync(createdPath));
            }

            return false;
        }

        if (type == BaseItemKind.Movie && TryImportMovie(createdPath, source))
        {
            return true;
        }

        TriggerLibraryScan();
        return false;
    }

    internal Folder? FindOwningLibraryFolder(string itemFolderPath)
    {
        if (string.IsNullOrWhiteSpace(itemFolderPath))
        {
            return null;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(itemFolderPath));
        while (!string.IsNullOrEmpty(current))
        {
            var normalized = Path.TrimEndingDirectorySeparator(current);
            if (_libraryManager.FindByPath(normalized, true) is Folder folder && folder is not CollectionFolder)
            {
                return folder;
            }

            var parent = Path.GetDirectoryName(normalized);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, normalized, comparison))
            {
                break;
            }

            current = parent;
        }

        return null;
    }

    /// <summary>
    /// Creates the movie item straight from its new folder, with the catalog metadata set in memory, so its page
    /// opens without waiting for a full library scan. Reading the NFO and online metadata happen in the background.
    /// </summary>
    private bool TryImportMovie(string movieFolder, BaseItemDto? source)
    {
        if (_fileSystem == null || _providerManager == null)
        {
            return false;
        }

        if (_libraryManager.IsScanRunning)
        {
            _logger.LogDebug("[PersistenceService] Library scan is running; deferring direct movie import for {Path}", movieFolder);
            return false;
        }

        try
        {
            if (FindOwningLibraryFolder(movieFolder) is not { } libraryFolder)
            {
                _logger.LogInformation("[PersistenceService] No library owns the movie folder or an ancestor; using a library scan");
                return false;
            }

            var directoryService = new DirectoryService(_fileSystem);
            if (_libraryManager.ResolvePath(_fileSystem.GetDirectoryInfo(movieFolder), libraryFolder, directoryService, CollectionType.movies) is not Movie movie)
            {
                return false;
            }

            if (_libraryManager.GetItemById(movie.Id) is not Movie existing)
            {
                if (source != null)
                {
                    ApplyCatalogFields(movie, source);
                }

                movie.PresentationUniqueKey = movie.CreatePresentationUniqueKey();
                libraryFolder.AddChild(movie);
                existing = movie;
            }

            var options = new MetadataRefreshOptions(directoryService)
            {
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh
            };
            var refreshLease = TrackUse(movieFolder);
            _ = Task.Run(async () =>
            {
                using var _ = refreshLease;
                try
                {
                    if (!Directory.Exists(movieFolder) || _libraryManager.GetItemById(existing.Id) == null)
                    {
                        return;
                    }

                    await _providerManager.RefreshSingleItem(existing, options, CancellationToken.None).ConfigureAwait(false);
                    _logger.LogInformation("[PersistenceService] Loaded online metadata for movie {Name}", existing.Name);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("[PersistenceService] Background movie metadata refresh failed ({ErrorType})", ex.GetType().Name);
                }
            });

            _logger.LogInformation("[PersistenceService] Imported movie {Name}", existing.Name);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PersistenceService] Direct movie import failed ({ErrorType}); falling back to a library scan", ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Creates the series, its seasons and every episode in one pass, with numbers, parent links and catalog
    /// metadata set in memory (the approach Gelato uses), so the whole show is browsable right away.
    /// Reading the NFOs and fetching online metadata happen in the background afterwards.
    /// </summary>
    private async Task<bool> TryImportSeriesAsync(string seriesPath, IReadOnlyList<BaseItemDto>? catalogEpisodes)
    {
        if (_fileSystem == null || _providerManager == null)
        {
            return false;
        }

        if (_libraryManager.IsScanRunning)
        {
            _logger.LogDebug("[PersistenceService] Library scan is running; deferring direct series import for {Path}", seriesPath);
            return false;
        }

        try
        {
            // Library views are virtual; series belong under the physical folder each view points at (or an ancestor root).
            if (FindOwningLibraryFolder(seriesPath) is not { } libraryFolder)
            {
                _logger.LogInformation("[PersistenceService] No library owns the series folder or an ancestor; using a library scan");
                return false;
            }

            var directoryService = new DirectoryService(_fileSystem);
            if (_libraryManager.FindByPath(seriesPath, true) is not Series series)
            {
                if (_libraryManager.ResolvePath(_fileSystem.GetDirectoryInfo(seriesPath), libraryFolder, directoryService, CollectionType.tvshows) is not Series resolvedSeries)
                {
                    return false;
                }
                series = resolvedSeries;

                libraryFolder.AddChild(series);
            }

            // Non-recursive: creates every season and reads the locked series/season NFOs, but no episodes yet.
            await series.ValidateChildren(new Progress<double>(), new MetadataRefreshOptions(directoryService), recursive: false).ConfigureAwait(false);
            var seasons = _libraryManager.GetItemsResult(new InternalItemsQuery
                {
                    ParentId = series.Id, IncludeItemTypes = [BaseItemKind.Season]
                }).Items
                .OfType<Season>()
                .OrderBy(season => season.IndexNumber is null or 0 ? int.MaxValue : season.IndexNumber)
                .ToList();

            // New episodes inherit their parents' lock, and locked items skip even their own NFO (no names or
            // numbers). Unlock the parents without saving NFOs; the locked files keep online lookups away until
            // RefreshSeriesOnlineAsync runs.
            foreach (var parent in seasons.Cast<BaseItem>().Prepend(series).Where(parent => parent.IsLocked))
            {
                parent.IsLocked = false;
                await _libraryManager.UpdateItemAsync(parent, parent.GetParent(), ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
            }

            var catalogEpisodeIndex = IndexCatalogEpisodes(catalogEpisodes);
            var created = 0;
            foreach (var season in seasons)
            {
                created += CreateSeasonEpisodes(series, season, catalogEpisodeIndex);
            }

            var refreshLease = TrackUse(seriesPath);
            _ = Task.Run(async () =>
            {
                using var _ = refreshLease;
                try
                {
                    if (!Directory.Exists(seriesPath))
                    {
                        return;
                    }

                    foreach (var season in seasons)
                    {
                        if (!Directory.Exists(seriesPath))
                        {
                            return;
                        }

                        await RefreshSeasonAsync(season).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("[PersistenceService] Reading season metadata failed ({ErrorType}); queuing a library scan", ex.GetType().Name);
                    TriggerLibraryScan();
                    await RefreshSeriesAfterScanAsync(seriesPath).ConfigureAwait(false);
                    return;
                }

                await RefreshSeriesOnlineAsync(seriesPath).ConfigureAwait(false);
            });

            _logger.LogInformation("[PersistenceService] Imported {Name}: {Seasons} season(s), {Episodes} episode(s)",
                series.Name, seasons.Count, created);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PersistenceService] Direct series import failed ({ErrorType}); falling back to a library scan", ex.GetType().Name);
            return false;
        }
    }

    private static Dictionary<(int Season, int Episode), BaseItemDto>? IndexCatalogEpisodes(IReadOnlyList<BaseItemDto>? catalogEpisodes)
    {
        if (catalogEpisodes == null || catalogEpisodes.Count == 0)
        {
            return null;
        }

        var index = new Dictionary<(int Season, int Episode), BaseItemDto>(catalogEpisodes.Count);
        foreach (var candidate in catalogEpisodes)
        {
            if (candidate.ParentIndexNumber is int seasonNumber && candidate.IndexNumber is int episodeNumber)
            {
                index.TryAdd((seasonNumber, episodeNumber), candidate);
            }
        }

        return index;
    }

    /// <summary>
    /// Creates a season's episodes with season/episode numbers, series and season links and catalog metadata already
    /// set. Saved without numbers, episodes sort before S1E1 and briefly become "Next Up"; saved without a series link,
    /// they are missing from the show.
    /// </summary>
    private int CreateSeasonEpisodes(Series series, Season season, Dictionary<(int Season, int Episode), BaseItemDto>? catalogEpisodeIndex)
    {
        var directoryService = new DirectoryService(_fileSystem!);
        var existing = _libraryManager.GetItemsResult(new InternalItemsQuery
        {
            ParentId = season.Id, IncludeItemTypes = [BaseItemKind.Episode]
        }).Items.Select(item => item.Id).ToHashSet();
        var episodes = _libraryManager.ResolvePaths(
                directoryService.GetFileSystemEntries(season.Path), directoryService, season,
                _libraryManager.GetLibraryOptions(season), CollectionType.tvshows)
            .OfType<Episode>()
            .Where(episode => !existing.Contains(episode.Id))
            .ToList();
        foreach (var episode in episodes)
        {
            _libraryManager.FillMissingEpisodeNumbersFromPath(episode, false);
            episode.ParentIndexNumber ??= season.IndexNumber;
            episode.SeriesId = series.Id;
            episode.SeriesName = series.Name;
            episode.SeriesPresentationUniqueKey = series.PresentationUniqueKey;
            episode.SeasonId = season.Id;
            episode.SeasonName = season.Name;
            // Episode lists group by this key; left empty, all new episodes collapse into one entry.
            episode.PresentationUniqueKey = episode.CreatePresentationUniqueKey();
            if (catalogEpisodeIndex != null &&
                episode.ParentIndexNumber is int seasonNumber &&
                episode.IndexNumber is int episodeNumber &&
                catalogEpisodeIndex.TryGetValue((seasonNumber, episodeNumber), out var metadata))
            {
                ApplyCatalogFields(episode, metadata);
            }
        }

        if (episodes.Count > 0)
        {
            _libraryManager.CreateItems(episodes, season, CancellationToken.None);
        }

        return episodes.Count;
    }

    /// <summary>
    /// Reads a season's NFOs and local artwork once its episodes exist, and re-links any episode that lost its series.
    /// </summary>
    private async Task RefreshSeasonAsync(Season season)
    {
        using var activity = TrackUse(season.Path);
        if (string.IsNullOrEmpty(season.Path) || !Directory.Exists(season.Path))
        {
            return;
        }

        var directoryService = new DirectoryService(_fileSystem!);
        await season.ValidateChildren(new Progress<double>(), new MetadataRefreshOptions(directoryService), recursive: true).ConfigureAwait(false);

        // Rarely an episode is saved before its series link resolves; it then disappears from the show and Next Up.
        var orphans = _libraryManager.GetItemsResult(new InternalItemsQuery
        {
            ParentId = season.Id, IncludeItemTypes = [BaseItemKind.Episode]
        }).Items.OfType<Episode>().Where(episode => episode.SeriesId == Guid.Empty).ToList();
        foreach (var episode in orphans)
        {
            await episode.RefreshMetadata(new MetadataRefreshOptions(directoryService) { ForceSave = true }, CancellationToken.None).ConfigureAwait(false);
        }

        if (orphans.Count > 0)
        {
            _logger.LogInformation("[PersistenceService] Re-linked {Count} episode(s) of {Season}", orphans.Count, season.Name);
        }
    }

    /// <summary>
    /// Returns the season shown first on the details page and how many episode files it has, so callers can wait
    /// for just that season instead of the whole series scan.
    /// </summary>
    public (int Season, int EpisodeCount)? GetFirstSeasonFileCount(BaseItemDto series)
    {
        var seriesPath = GetSeriesFolderPath(series);
        if (!Directory.Exists(seriesPath))
        {
            return null;
        }

        var seasons = Directory.EnumerateDirectories(seriesPath)
            .Select(path => (Path: path, Match: SeasonFolderRegex.Match(Path.GetFileName(path))))
            .Where(entry => entry.Match.Success)
            .Select(entry => (entry.Path, Number: int.Parse(entry.Match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)))
            .OrderBy(entry => entry.Number == 0 ? int.MaxValue : entry.Number)
            .ToList();
        if (seasons.Count == 0)
        {
            return null;
        }

        return (seasons[0].Number, Directory.EnumerateFiles(seasons[0].Path, "*.strm").Count());
    }

    /// <summary>
    /// Fallback for series added by a full library scan: wait for the scan, then fetch online metadata.
    /// Refreshing while the scan still runs lets the scan save its stale, locked copy over ours.
    /// </summary>
    private async Task RefreshSeriesAfterScanAsync(string seriesPath)
    {
        try
        {
            if (!Directory.Exists(seriesPath))
            {
                return;
            }

            var expectedEpisodes = Directory.EnumerateFiles(seriesPath, "*.strm", SearchOption.AllDirectories).Count();
            Series? series = null;
            var idlePolls = 0;
            for (var attempt = 0; attempt < 300; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                if (!Directory.Exists(seriesPath))
                {
                    return;
                }

                series ??= _libraryManager.FindByPath(seriesPath, true) as Series;
                if (series == null || _libraryManager.IsScanRunning)
                {
                    idlePolls = 0;
                    continue;
                }

                var count = _libraryManager.GetItemsResult(new InternalItemsQuery
                {
                    ParentId = series.Id, Recursive = true, IncludeItemTypes = [BaseItemKind.Episode]
                }).Items.Count;
                if (count >= expectedEpisodes || ++idlePolls >= 3)
                {
                    break;
                }
            }

            if (series == null || _libraryManager.IsScanRunning)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PersistenceService] Waiting for the series scan failed ({ErrorType})", ex.GetType().Name);
            return;
        }

        await RefreshSeriesOnlineAsync(seriesPath).ConfigureAwait(false);
    }

    /// <summary>
    /// Series and season NFOs are written locked so the import reaches episodes in seconds.
    /// Afterwards, unlock them and fetch cast, artwork and season posters from online providers.
    /// </summary>
    private async Task RefreshSeriesOnlineAsync(string seriesPath)
    {
        using var activity = TrackUse(seriesPath);
        try
        {
            if (!Directory.Exists(seriesPath))
            {
                return;
            }

            // Re-read the series so the catalog name/artwork applied by the resolver is kept.
            if (_libraryManager.FindByPath(seriesPath, true) is not Series series)
            {
                return;
            }

            var seriesRoot = TemporaryItemActivity.GetLibraryRoot(Config, seriesPath, series: true) ?? seriesPath;
            await RemoveLockAsync(Path.Combine(seriesPath, "tvshow.nfo"), seriesRoot).ConfigureAwait(false);
            var seasons = _libraryManager.GetItemsResult(new InternalItemsQuery
            {
                ParentId = series.Id, IncludeItemTypes = [BaseItemKind.Season]
            }).Items;
            foreach (var season in seasons)
            {
                if (string.IsNullOrEmpty(season.Path) || !Directory.Exists(season.Path))
                {
                    continue;
                }

                await RemoveLockAsync(Path.Combine(season.Path, "season.nfo"), seriesRoot).ConfigureAwait(false);
            }

            var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem!))
            {
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh
            };
            foreach (var item in seasons.Prepend(series))
            {
                if (!Directory.Exists(seriesPath))
                {
                    return;
                }

                item.IsLocked = false;
                await _libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
                await _providerManager!.RefreshSingleItem(item, options, CancellationToken.None).ConfigureAwait(false);
            }

            _logger.LogInformation("[PersistenceService] Loaded online metadata for series {Name}", series.Name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PersistenceService] Background series metadata refresh failed ({ErrorType})", ex.GetType().Name);
        }
    }

    public static async Task RemoveLockAsync(string nfoPath, string? rootPath = null)
    {
        if (string.IsNullOrWhiteSpace(nfoPath) || !Path.IsPathFullyQualified(nfoPath) || !File.Exists(nfoPath))
        {
            return;
        }

        EnsureNoReparsePointOnPath(nfoPath, rootPath);

        var document = XDocument.Load(nfoPath);
        var locks = document.Root?.Elements("lockdata").ToList();
        if (locks is { Count: > 0 })
        {
            locks.ForEach(element => element.Remove());
            await WriteFileAtomicallyAsync(nfoPath, document.ToString(), CancellationToken.None, parentDirectoryValidated: true).ConfigureAwait(false);
        }
    }

    private static Task WriteSeasonMetadataAsync(
        string seasonPath,
        int seasonNumber,
        CancellationToken cancellationToken,
        bool parentDirectoryValidated = false)
    {
        var path = Path.Combine(seasonPath, "season.nfo");
        if (File.Exists(path))
        {
            return Task.CompletedTask;
        }

        var root = new XElement("season",
            new XElement("title", seasonNumber == 0 ? "Specials" : $"Season {seasonNumber}"),
            new XElement("seasonnumber", seasonNumber),
            new XElement("lockdata", "true"));
        return WriteFileAtomicallyAsync(path, new XDocument(root).ToString(), cancellationToken, parentDirectoryValidated);
    }

    /// <summary>
    /// Persist a single episode as a .strm file.
    /// </summary>
    private async Task PersistEpisodeAsync(
        BaseItemDto episode,
        BaseItemDto series,
        string writeRoot,
        string seasonPath,
        int seasonNumber,
        string seriesIdForUrl,
        bool isAnime,
        CancellationToken cancellationToken,
        bool parentDirectoryValidated = false,
        string? sanitizedSeriesTitle = null)
    {
        var episodeNumber = episode.IndexNumber ?? 1;
        var seriesTitle = sanitizedSeriesTitle ?? SanitizeFileName(series.Name ?? "Unknown", MaxTitleNameLength);
        var episodeTitle = SanitizeFileName(episode.Name ?? $"Episode {episodeNumber}", MaxEpisodeNameLength);

        // Format: "Series Name - S01E01 - Episode Title.strm"
        var fileName = $"{seriesTitle} - S{seasonNumber:D2}E{episodeNumber:D2} - {episodeTitle}.strm";
        var filePath = Path.Combine(seasonPath, fileName);
        var nfoPath = Path.ChangeExtension(filePath, ".nfo");

        ValidateWriteTarget(writeRoot, filePath, parentDirectoryValidated);
        ValidateWriteTarget(writeRoot, nfoPath, parentDirectoryValidated);
        EnsureSafeStrmOverwrite(filePath, parentDirectoryValidated);

        // Build .strm content with placeholder URL
        // The mediarow:// placeholder identifies the episode; real streams are resolved at playback time
        string strmContent;
        if (isAnime)
        {
            var anilistId = series.ProviderIds?.GetValueOrDefault("AniList") ?? seriesIdForUrl;
            // Single .strm file - audio version selection happens at playback time via MediaSources
            strmContent = $"{StrmMarker.Scheme}anime/{anilistId}/{episodeNumber}";
        }
        else
        {
            strmContent = $"{StrmMarker.Scheme}tv/{seriesIdForUrl}/{seasonNumber}/{episodeNumber}";
        }

        // Append Stremio source mapping if available (for mapped official order items)
        if (episode.ProviderIds != null)
        {
            var stremioS = episode.ProviderIds.GetValueOrDefault("StremioSeason");
            var stremioE = episode.ProviderIds.GetValueOrDefault("StremioEpisode");
            if (!string.IsNullOrEmpty(stremioS) && !string.IsNullOrEmpty(stremioE))
            {
                // Determine separator (? or &) based on existing URL
                var separator = strmContent.Contains('?') ? "&" : "?";
                strmContent += $"{separator}stremioS={stremioS}&stremioE={stremioE}";
            }
        }

        await WriteFileAtomicallyAsync(filePath, strmContent, cancellationToken, parentDirectoryValidated);
        await WriteMetadataAsync(nfoPath, episode, "episodedetails", cancellationToken, parentDirectoryValidated);
        _logger.LogDebug("[PersistenceService] Created episode: {Path}", filePath);
    }

    private void ValidatePersistence(BaseItemDto item)
    {
        string category = item.Type == BaseItemKind.Movie ? "movies" : MediarowService.IsAnime(item) ? "anime" : "tv";
        if (!Config.EnablePersistence || !Path.IsPathFullyQualified(Config.GetPersistencePath(category)))
        {
            throw new InvalidOperationException("Persistence requires an enabled, absolute library folder.");
        }

        if (item.ProviderIds?.Any(pair => (pair.Key is "Imdb" or "Tmdb" or "Tvdb" or "AniList") && !string.IsNullOrWhiteSpace(pair.Value)) != true)
        {
            throw new InvalidOperationException("The title requires a metadata provider ID before persistence.");
        }

        if (Config.StreamProvider == StreamProvider.AIOStreams &&
            (item.ProviderIds?.GetValueOrDefault("Imdb") is not string imdb || !Regex.IsMatch(imdb, @"^tt[0-9]+$", RegexOptions.CultureInvariant)))
        {
            throw new InvalidOperationException("AIOStreams playback requires a movie or series IMDb ID.");
        }
    }

    private async Task WriteMetadataAsync(
        string path,
        BaseItemDto item,
        string elementName,
        CancellationToken cancellationToken,
        bool parentDirectoryValidated = false)
    {
        if (File.Exists(path))
        {
            return;
        }

        var root = new XElement(elementName, new XElement("title", item.Name ?? "Unknown"));
        if (elementName == "tvshow" && !string.IsNullOrWhiteSpace(item.Status))
        {
            root.Add(new XElement("status", item.Status));
        }
        foreach (var pair in item.ProviderIds ?? new Dictionary<string, string>())
        {
            if (pair.Key is "Imdb" or "Tmdb" or "Tvdb" or "AniList")
            {
                root.Add(new XElement("uniqueid", new XAttribute("type", pair.Key.ToLowerInvariant()),
                    new XAttribute("default", pair.Key == "Imdb" ? "true" : "false"), pair.Value));
            }
        }

        if (item.ProductionYear.HasValue) root.Add(new XElement("year", item.ProductionYear.Value));
        if (item.PremiereDate.HasValue)
        {
            var date = item.PremiereDate.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            root.Add(new XElement("premiered", date), new XElement("aired", date));
        }
        if (item.RunTimeTicks > 0) root.Add(new XElement("runtime", item.RunTimeTicks.Value / TimeSpan.TicksPerMinute));
        if (!string.IsNullOrWhiteSpace(item.Overview)) root.Add(new XElement("plot", item.Overview));
        if (item.ParentIndexNumber.HasValue) root.Add(new XElement("season", item.ParentIndexNumber.Value));
        if (item.IndexNumber.HasValue) root.Add(new XElement("episode", item.IndexNumber.Value));
        foreach (var genre in item.Genres ?? []) root.Add(new XElement("genre", genre));
        if (elementName == "movie" && item.People is { Length: > 0 })
        {
            foreach (var person in item.People)
            {
                if (string.IsNullOrWhiteSpace(person.Name))
                {
                    continue;
                }

                switch (person.Type)
                {
                    case PersonKind.Actor:
                        var actorElement = new XElement("actor", new XElement("name", person.Name));
                        if (!string.IsNullOrWhiteSpace(person.Role))
                        {
                            actorElement.Add(new XElement("role", person.Role));
                        }

                        var thumb = person.Id != Guid.Empty ? _itemCache.GetImageUrl(person.Id) : null;
                        if (!string.IsNullOrWhiteSpace(thumb))
                        {
                            actorElement.Add(new XElement("thumb", thumb));
                        }

                        root.Add(actorElement);
                        break;
                    case PersonKind.Director:
                        root.Add(new XElement("director", person.Name));
                        break;
                    case PersonKind.Writer:
                        root.Add(new XElement("credits", person.Name));
                        break;
                }
            }
        }
        var poster = _itemCache.GetImageUrl(item.Id);
        if (!string.IsNullOrWhiteSpace(poster)) root.Add(new XElement("thumb", poster));
        // Catalog NFOs already carry the title, plot, dates and artwork. Locking them stops the first library scan
        // from querying online providers for every item, which made large series take minutes to appear.
        // Series locks are removed again once the scan finishes (see CompleteSeriesMetadataAsync).
        if (elementName is "episodedetails" or "tvshow") root.Add(new XElement("lockdata", "true"));
        await WriteFileAtomicallyAsync(path, new XDocument(root).ToString(), cancellationToken, parentDirectoryValidated);
    }

    private static async Task WriteFileAtomicallyAsync(
        string path,
        string content,
        CancellationToken cancellationToken,
        bool parentDirectoryValidated = false)
    {
        if (parentDirectoryValidated)
        {
            EnsureNoReparsePointOnTargetOnly(path);
        }
        else
        {
            EnsureNoReparsePointOnPath(path);
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var moved = false;
        try
        {
            await File.WriteAllTextAsync(temporary, content, cancellationToken);
            if (parentDirectoryValidated)
            {
                EnsureNoReparsePointOnTargetOnly(path);
            }
            else
            {
                EnsureNoReparsePointOnPath(path);
            }
            File.Move(temporary, path, overwrite: true);
            moved = true;
        }
        finally
        {
            if (!moved && File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static void ValidateWriteTarget(string rootPath, string targetPath, bool parentDirectoryValidated = false)
    {
        if (!Path.IsPathFullyQualified(rootPath) || !Path.IsPathFullyQualified(targetPath))
        {
            throw new InvalidOperationException("Persistence target paths must be fully qualified.");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        var rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;

        if (!normalizedTarget.StartsWith(rootPrefix, comparison))
        {
            throw new InvalidOperationException("Persistence target path escapes the configured library root.");
        }

        if (parentDirectoryValidated)
        {
            EnsureNoReparsePointOnTargetOnly(normalizedTarget);
        }
        else
        {
            EnsureNoReparsePointOnPath(normalizedTarget, normalizedRoot);
        }
    }

    private static void EnsureNoReparsePointOnTargetOnly(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Persistence path must not be empty.");
        }

        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if ((File.Exists(normalized) || Directory.Exists(normalized)) &&
            (File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Refusing to write through a symlink or junction.");
        }
    }

    private static void EnsureNoReparsePointOnPath(string path, string? stopAtRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Persistence path must not be empty.");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var normalizedStop = string.IsNullOrWhiteSpace(stopAtRoot)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(stopAtRoot));

        if ((File.Exists(normalized) || Directory.Exists(normalized)) &&
            (File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Refusing to write through a symlink or junction.");
        }

        for (var current = Path.GetDirectoryName(normalized);
             !string.IsNullOrEmpty(current);
             current = Path.GetDirectoryName(current))
        {
            var normalizedCurrent = Path.TrimEndingDirectorySeparator(current);
            // Stop at the admin-configured library root so symlinked NAS/Docker mounts or Windows junctions
            // above the root do not break persistence, while symlinks inside the managed root remain blocked.
            if (normalizedStop != null && string.Equals(normalizedCurrent, normalizedStop, comparison))
            {
                break;
            }

            if (Directory.Exists(normalizedCurrent) && (File.GetAttributes(normalizedCurrent) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Refusing to write under a symlink or junction ancestor.");
            }

            var parent = Path.GetDirectoryName(normalizedCurrent);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, normalizedCurrent, comparison))
            {
                break;
            }
        }
    }

    public static void EnsureSafeStrmOverwrite(string filePath, bool parentDirectoryValidated = false)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        if (parentDirectoryValidated)
        {
            EnsureNoReparsePointOnTargetOnly(filePath);
        }
        else
        {
            EnsureNoReparsePointOnPath(filePath);
        }

        if (new FileInfo(filePath).Length > 4096 || !StrmMarker.IsMarker(File.ReadAllText(filePath).Trim()))
        {
            throw new InvalidOperationException("Refusing to overwrite an existing non-Mediarow .strm file.");
        }
    }

    /// <summary>
    /// Check if an item with the given provider ID exists in Jellyfin's library.
    /// </summary>
    public bool ItemExistsInLibrary(string providerName, string providerId)
    {
        var query = new InternalItemsQuery
        {
            HasAnyProviderId = new Dictionary<string, string> { { providerName, providerId } },
            Recursive = true
        };

        var result = _libraryManager.GetItemsResult(query);
        return result.TotalRecordCount > 0;
    }

    public BaseItem? FindExistingLibraryItem(BaseItemDto item)
    {
        var providerIds = item.ProviderIds;
        if (providerIds == null || providerIds.Count == 0)
        {
            return null;
        }

        // Fast path: check persisted destination path first (1 indexed lookup instead of sequential provider DB queries).
        string category = item.Type == BaseItemKind.Movie ? "movies" : MediarowService.IsAnime(item) ? "anime" : "tv";
        if (Path.IsPathFullyQualified(Config.GetPersistencePath(category)))
        {
            var path = item.Type == BaseItemKind.Series ? GetSeriesFolderPath(item) : GetMovieFilePath(item);
            var byPath = _libraryManager.FindByPath(path, item.Type == BaseItemKind.Series);
            if (byPath?.GetBaseItemKind() == item.Type) return byPath;
        }

        var providerPriority = item.Type == BaseItemKind.Series
            ? new[] { "Imdb", "Tvdb", "Tmdb", "AniList" }
            : new[] { "Imdb", "Tmdb", "Tvdb", "AniList" };

        var lookupIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var providerName in providerPriority)
        {
            if (providerIds.TryGetValue(providerName, out var providerId) && !string.IsNullOrWhiteSpace(providerId))
            {
                lookupIds[providerName] = providerId;
            }
        }

        if (lookupIds.Count == 0)
        {
            return null;
        }

        var query = new InternalItemsQuery
        {
            HasAnyProviderId = lookupIds,
            Recursive = true,
            Limit = 1
        };

        if (item.Type == BaseItemKind.Movie)
        {
            query.IncludeItemTypes = new[] { BaseItemKind.Movie };
        }
        else if (item.Type == BaseItemKind.Series)
        {
            query.IncludeItemTypes = new[] { BaseItemKind.Series };
        }

        var result = _libraryManager.GetItemsResult(query);
        return result.Items.FirstOrDefault();
    }

    public string GetMovieFilePath(BaseItemDto movie)
    {
        var year = movie.ProductionYear?.ToString() ?? "Unknown";
        var title = SanitizeFileName(movie.Name ?? "Unknown", MaxTitleNameLength);
        var folderName = BuildTitleFolderName(movie);
        return Path.Combine(Config.GetPersistencePath("movies"), folderName, $"{title} ({year}).strm");
    }

    private static string BuildTitleFolderName(BaseItemDto item)
    {
        var year = item.ProductionYear?.ToString() ?? "Unknown";
        var title = SanitizeFileName(item.Name ?? "Unknown", MaxTitleNameLength);
        var providerId = GetProviderIdTag(item);
        return string.IsNullOrEmpty(providerId)
            ? $"{title} ({year})"
            : $"{title} ({year}) {providerId}";
    }

    public async Task ApplyCatalogMetadataAsync(BaseItem target, BaseItemDto source, CancellationToken cancellationToken)
    {
        using var activity = TrackUse(target.Path);
        ApplyCatalogFields(target, source);
        await _libraryManager.UpdateItemAsync(target, target.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken);
    }

    private void ApplyCatalogFields(BaseItem target, BaseItemDto source)
    {
        target.Name = source.Name ?? target.Name;
        target.Overview = source.Overview ?? target.Overview;
        target.PremiereDate = source.PremiereDate ?? target.PremiereDate;
        target.ProductionYear = source.ProductionYear ?? target.ProductionYear;
        target.CommunityRating = source.CommunityRating ?? target.CommunityRating;
        target.Genres = source.Genres ?? target.Genres;
        if (source.RunTimeTicks > 0) target.RunTimeTicks = source.RunTimeTicks;
        foreach (var pair in source.ProviderIds ?? [])
        {
            if (pair.Key is "Imdb" or "Tmdb" or "Tvdb" or "AniList") target.SetProviderId(pair.Key, pair.Value);
        }

        var poster = _itemCache.GetImageUrl(source.Id);
        if (!string.IsNullOrWhiteSpace(poster))
        {
            target.SetImage(new ItemImageInfo { Path = poster, Type = ImageType.Primary, DateModified = DateTime.UtcNow }, 0);
        }
        var backdrop = _itemCache.GetBackdropUrl(source.Id);
        if (!string.IsNullOrWhiteSpace(backdrop))
        {
            target.SetImage(new ItemImageInfo { Path = backdrop, Type = ImageType.Backdrop, DateModified = DateTime.UtcNow }, 0);
        }
    }

    /// <summary>
    /// Get the provider ID tag for folder naming (e.g., "[imdbid-tt1234567]").
    /// </summary>
    private static string GetProviderIdTag(BaseItemDto item)
    {
        var providerIds = item.ProviderIds;
        if (providerIds == null)
        {
            return "";
        }

        // Check for AniList first (for anime)
        if (providerIds.TryGetValue("AniList", out var anilistId) && !string.IsNullOrEmpty(anilistId))
        {
            return $"[anilistid-{SanitizeFileName(anilistId, MaxProviderIdLength)}]";
        }

        // Then IMDB
        if (providerIds.TryGetValue("Imdb", out var imdbId) && !string.IsNullOrEmpty(imdbId))
        {
            return $"[imdbid-{SanitizeFileName(imdbId, MaxProviderIdLength)}]";
        }

        // Then TVDB
        if (providerIds.TryGetValue("Tvdb", out var tvdbId) && !string.IsNullOrEmpty(tvdbId))
        {
            return $"[tvdbid-{SanitizeFileName(tvdbId, MaxProviderIdLength)}]";
        }

        // Then TMDB
        if (providerIds.TryGetValue("Tmdb", out var tmdbId) && !string.IsNullOrEmpty(tmdbId))
        {
            return $"[tmdbid-{SanitizeFileName(tmdbId, MaxProviderIdLength)}]";
        }

        return "";
    }

    /// <summary>
    /// Sanitize a string for use in file/folder names.
    /// </summary>
    public static string SanitizeFileName(string name, int maxLength = MaxTitleNameLength)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "Unknown";
        }

        // Remove ASCII control characters (0x00-0x1F), invalid filesystem characters, and any path-traversal dot pairs
        var sanitized = InvalidCharsRegex.Replace(name, "").Replace("..", string.Empty, StringComparison.Ordinal);

        // Collapse whitespace runs to a single space
        sanitized = WhitespaceRegex.Replace(sanitized, " ");

        // Trim leading/trailing spaces and dots
        sanitized = sanitized.Trim(' ', '.');

        if (maxLength > 0 && sanitized.Length > maxLength)
        {
            sanitized = sanitized[..maxLength].Trim(' ', '.');
        }

        if (string.IsNullOrEmpty(sanitized))
        {
            return "Unknown";
        }

        // Prefix Windows reserved device names (CON, PRN, AUX, NUL, COM1-9, LPT1-9)
        if (WindowsReservedNameRegex.IsMatch(sanitized))
        {
            sanitized = "_" + sanitized;
            if (maxLength > 0 && sanitized.Length > maxLength)
            {
                sanitized = sanitized[..maxLength].Trim(' ', '.');
            }
        }

        return string.IsNullOrEmpty(sanitized) ? "Unknown" : sanitized;
    }

    /// <summary>
    /// Trigger a library scan for the specified path.
    /// </summary>
    public void TriggerLibraryScan()
    {
        if (!Config.TriggerLibraryScan)
        {
            _logger.LogDebug("[PersistenceService] Library scan disabled in config");
            return;
        }

        try
        {
            // Queue a library scan
            _libraryManager.QueueLibraryScan();
            _logger.LogInformation("[PersistenceService] Triggered library scan");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PersistenceService] Failed to trigger library scan");
            throw;
        }
    }

    /// <summary>
    /// Get the folder path for a persisted series.
    /// </summary>
    public string GetSeriesFolderPath(BaseItemDto series)
    {
        var isAnime = MediarowService.IsAnime(series);
        var subFolder = isAnime ? "anime" : "tv";
        var folderName = BuildTitleFolderName(series);
        return Path.Combine(Config.GetPersistencePath(subFolder), folderName);
    }

    /// <summary>
    /// Check for and persist any new episodes for an existing persisted series.
    /// </summary>
    /// <returns>The number of new episodes added.</returns>
    public async Task<int> UpdateSeriesAsync(BaseItemDto series, CancellationToken cancellationToken = default)
    {
        using var activity = TrackUse(GetSeriesFolderPath(series));
        if (series.Type != BaseItemKind.Series)
        {
            return 0;
        }

        // Get cached episodes (already fetched by EnrichSeriesDtoAsync)
        var cachedEpisodes = _itemCache.GetEpisodesForSeries(series.Id);
        if (cachedEpisodes == null || cachedEpisodes.Count == 0)
        {
            _logger.LogDebug("[PersistenceService] No cached episodes for series: {Name}", series.Name);
            return 0;
        }

        // Get series folder path
        var seriesPath = GetSeriesFolderPath(series);
        if (!Directory.Exists(seriesPath))
        {
            _logger.LogDebug("[PersistenceService] Series not persisted yet: {Name}", series.Name);
            return 0;
        }

        var written = await WriteNewEpisodesAsync(series, seriesPath, cachedEpisodes, cancellationToken).ConfigureAwait(false);
        return written.Count;
    }

    /// <summary>
    /// Writes .strm/.nfo files for aired, non-special catalog episodes missing from <paramref name="seriesPath"/>.
    /// New season folders get a season.nfo. Path-based so localized series names cannot point at the wrong folder.
    /// </summary>
    /// <returns>The (season, episode) numbers written.</returns>
    public async Task<IReadOnlyList<(int Season, int Episode)>> WriteNewEpisodesAsync(
        BaseItemDto series,
        string seriesPath,
        IReadOnlyList<BaseItemDto> catalogEpisodes,
        CancellationToken cancellationToken = default)
    {
        using var activity = TrackUse(seriesPath);
        if (!Directory.Exists(seriesPath) || catalogEpisodes.Count == 0)
        {
            return [];
        }

        var imdbId = series.ProviderIds?.GetValueOrDefault("Imdb");
        var tvdbId = series.ProviderIds?.GetValueOrDefault("Tvdb");
        var seriesIdForUrl = imdbId ?? tvdbId;
        if (string.IsNullOrEmpty(seriesIdForUrl))
        {
            _logger.LogDebug("[PersistenceService] {Name} has no IMDb or TVDB id; cannot write episodes", series.Name);
            return [];
        }

        var existingEpisodes = ParseExistingEpisodes(Directory.GetFiles(seriesPath, "*.strm", SearchOption.AllDirectories));

        // Skip specials (season 0) and unaired episodes.
        var now = DateTime.UtcNow;
        var newEpisodes = catalogEpisodes
            .Where(e => e.ParentIndexNumber is > 0 && e.IndexNumber.HasValue)
            .Where(e => e.PremiereDate.HasValue && e.PremiereDate.Value <= now)
            .Where(e => !existingEpisodes.Contains((e.ParentIndexNumber!.Value, e.IndexNumber!.Value)))
            .GroupBy(e => (e.ParentIndexNumber!.Value, e.IndexNumber!.Value))
            .Select(group => group.First())
            .ToList();

        if (newEpisodes.Count == 0)
        {
            _logger.LogDebug("[PersistenceService] No new episodes for series: {Name}", series.Name);
            return [];
        }

        var writeRoot = TemporaryItemActivity.GetLibraryRoot(Config, seriesPath, series: true) ?? seriesPath;
        EnsureNoReparsePointOnPath(seriesPath, writeRoot);
        var isAnime = MediarowService.IsAnime(series);
        var seriesTitle = SanitizeFileName(series.Name ?? "Unknown", MaxTitleNameLength);
        var written = new List<(int Season, int Episode)>(newEpisodes.Count);
        var validatedSeasons = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var episode in newEpisodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var seasonNumber = episode.ParentIndexNumber!.Value;
            var seasonPath = FindSeasonFolder(seriesPath, seasonNumber) ?? Path.Combine(seriesPath, $"Season {seasonNumber:D2}");
            var seasonNfoPath = Path.Combine(seasonPath, "season.nfo");
            if (validatedSeasons.Add(seasonPath))
            {
                ValidateWriteTarget(writeRoot, seasonPath);
                ValidateWriteTarget(writeRoot, seasonNfoPath, parentDirectoryValidated: true);
                Directory.CreateDirectory(seasonPath);
                await WriteSeasonMetadataAsync(seasonPath, seasonNumber, cancellationToken, parentDirectoryValidated: true).ConfigureAwait(false);
            }
            await PersistEpisodeAsync(episode, series, writeRoot, seasonPath, seasonNumber, seriesIdForUrl, isAnime, cancellationToken, parentDirectoryValidated: true, sanitizedSeriesTitle: seriesTitle).ConfigureAwait(false);
            written.Add((seasonNumber, episode.IndexNumber!.Value));
        }

        _logger.LogInformation("[PersistenceService] Added {Count} new episodes for series: {Name}", written.Count, series.Name);
        return written;
    }

    private static string? FindSeasonFolder(string seriesPath, int seasonNumber)
    {
        return Directory.EnumerateDirectories(seriesPath)
            .FirstOrDefault(directory =>
            {
                var match = SeasonFolderRegex.Match(Path.GetFileName(directory));
                return match.Success && int.TryParse(match.Groups[1].Value, out var number) && number == seasonNumber;
            });
    }

    /// <summary>
    /// Adds newly written episode files of an already imported series straight into the library (no full scan), with
    /// series/season links set so native "Next Up" sees them immediately. Fires ItemAdded for each episode.
    /// </summary>
    /// <returns>Episodes created, or null when the series must be picked up by a library scan instead.</returns>
    public async Task<int?> ImportNewEpisodesAsync(
        string seriesPath,
        IReadOnlyList<BaseItemDto>? catalogEpisodes,
        CancellationToken cancellationToken = default)
    {
        using var activity = TrackUse(seriesPath);
        if (_fileSystem == null)
        {
            return null;
        }

        if (_libraryManager.IsScanRunning)
        {
            _logger.LogDebug("[PersistenceService] Library scan is running; deferring direct episode import for {Path}", seriesPath);
            return null;
        }

        try
        {
            if (_libraryManager.FindByPath(seriesPath, true) is not Series series)
            {
                return null;
            }

            var directoryService = new DirectoryService(_fileSystem);
            // Non-recursive: adds any new season folders without re-probing every existing episode.
            await series.ValidateChildren(new Progress<double>(), new MetadataRefreshOptions(directoryService), recursive: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            var seasons = _libraryManager.GetItemsResult(new InternalItemsQuery
                {
                    ParentId = series.Id, IncludeItemTypes = [BaseItemKind.Season]
                }).Items
                .OfType<Season>()
                .ToList();

            var relocked = new List<Season>();
            foreach (var season in seasons.Where(season => season.IsLocked))
            {
                // Locked parents make new episodes skip their own NFO (no names or numbers).
                season.IsLocked = false;
                await _libraryManager.UpdateItemAsync(season, season.GetParent(), ItemUpdateType.None, cancellationToken).ConfigureAwait(false);
                relocked.Add(season);
            }

            var catalogEpisodeIndex = IndexCatalogEpisodes(catalogEpisodes);
            var created = 0;
            var affected = new List<Season>();
            foreach (var season in seasons)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = CreateSeasonEpisodes(series, season, catalogEpisodeIndex);
                if (count > 0)
                {
                    created += count;
                    affected.Add(season);
                }
            }

            if (affected.Count > 0 || relocked.Count > 0)
            {
                var refreshLease = TrackUse(seriesPath);
                _ = Task.Run(async () =>
                {
                    using var _ = refreshLease;
                    try
                    {
                        if (!Directory.Exists(seriesPath) || _libraryManager.FindByPath(seriesPath, true) == null)
                        {
                            return;
                        }

                        foreach (var season in affected)
                        {
                            if (!Directory.Exists(seriesPath))
                            {
                                return;
                            }

                            await RefreshSeasonAsync(season).ConfigureAwait(false);
                        }

                        foreach (var season in relocked.Where(season => !string.IsNullOrEmpty(season.Path) && Directory.Exists(season.Path)))
                        {
                            await RemoveLockAsync(Path.Combine(season.Path, "season.nfo")).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("[PersistenceService] Refreshing new episodes of {Name} failed ({ErrorType})", series.Name, ex.GetType().Name);
                    }
                });
            }

            return created;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PersistenceService] Direct episode import failed ({ErrorType}); a library scan will pick them up", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Parse existing .strm files to get a set of (season, episode) tuples.
    /// </summary>
    private static HashSet<(int Season, int Episode)> ParseExistingEpisodes(string[] files)
    {
        var episodes = new HashSet<(int, int)>();

        // Pattern matches "S01E01" or "S1E1" format
        var regex = new Regex(@"S(\d+)E(\d+)", RegexOptions.IgnoreCase);

        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            var match = regex.Match(fileName);
            if (match.Success &&
                int.TryParse(match.Groups[1].Value, out var season) &&
                int.TryParse(match.Groups[2].Value, out var episode))
            {
                episodes.Add((season, episode));
            }
        }

        return episodes;
    }
}
