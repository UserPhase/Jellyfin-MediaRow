using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Models;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Service for fetching and managing subtitles for dynamic items.
/// </summary>
public class SubtitleService
{
    public const long MaxSubtitleFileBytes = 5 * 1024 * 1024;
    public static readonly TimeSpan DefaultMaxCacheAge = TimeSpan.FromDays(30);
    public const long DefaultMaxCacheBytes = 250L * 1024 * 1024;
    private const string LegacyTmpCachePath = "/tmp/jellyfin-mediarow-subtitles";
    private static readonly TimeSpan OpportunisticPruneInterval = TimeSpan.FromHours(1);
    private long _lastPruneUtcTicks;

    private readonly IOpenSubtitlesClient _openSubtitlesClient;
    private readonly DynamicItemCache _itemCache;
    private readonly ILogger<SubtitleService> _logger;
    private readonly IApplicationPaths? _appPaths;

    public SubtitleService(
        IOpenSubtitlesClient openSubtitlesClient,
        DynamicItemCache itemCache,
        ILogger<SubtitleService> logger,
        IApplicationPaths? appPaths = null)
    {
        _openSubtitlesClient = openSubtitlesClient;
        _itemCache = itemCache;
        _logger = logger;
        _appPaths = appPaths;
    }

    protected virtual PluginConfiguration Config => MediarowPlugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Check if subtitles are enabled and configured.
    /// </summary>
    public bool IsEnabled
    {
        get
        {
            var configEnabled = Config.EnableSubtitles;
            var clientConfigured = _openSubtitlesClient.IsConfigured;
            _logger.LogDebug("[SubtitleService] IsEnabled check: EnableSubtitles={ConfigEnabled}, ClientConfigured={ClientConfigured}",
                configEnabled, clientConfigured);
            return configEnabled && clientConfigured;
        }
    }

    /// <summary>
    /// Get the subtitle cache path, ensuring the directory exists and is not a symlink.
    /// </summary>
    internal string GetSubtitleCachePath()
    {
        var configured = Config.SubtitleCachePath?.Trim();
        var path = string.IsNullOrEmpty(configured) ||
            string.Equals(configured, LegacyTmpCachePath, StringComparison.Ordinal)
            ? (_appPaths != null
                ? Path.Combine(_appPaths.CachePath, "mediarow-subtitles")
                : Path.Combine(Path.GetTempPath(), "jellyfin-mediarow-subtitles"))
            : configured;

        path = Path.GetFullPath(path);
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
            _logger.LogDebug("[SubtitleService] Created subtitle cache directory: {Path}", path);
        }

        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Subtitle cache path must not be a symbolic link or junction.");
        }

        return path;
    }

    /// <summary>
    /// Get configured subtitle languages.
    /// </summary>
    private string[] GetLanguages()
    {
        var languages = Config.SubtitleLanguages;
        if (string.IsNullOrEmpty(languages))
        {
            return new[] { "en" };
        }

        return languages
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => SubtitleConverter.NormalizeLanguageCode(l))
            .Distinct()
            .ToArray();
    }

    /// <summary>
    /// Fetch and cache subtitles for a movie.
    /// </summary>
    public async Task<List<CachedSubtitle>> FetchMovieSubtitlesAsync(
        BaseItemDto movie,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            _logger.LogDebug("[Mediarow] Subtitles: Disabled or not configured, skipping for '{Name}'", movie.Name);
            return new List<CachedSubtitle>();
        }

        // Check cache first
        var cached = _itemCache.GetSubtitles(movie.Id);
        if (cached != null)
        {
            _logger.LogDebug("[SubtitleService] Using cached subtitles for movie: {Name}", movie.Name);
            return cached;
        }

        // Get IMDB ID
        var imdbId = movie.ProviderIds?.GetValueOrDefault("Imdb");
        if (string.IsNullOrEmpty(imdbId))
        {
            _logger.LogInformation("[Mediarow] Subtitles: No IMDB ID for movie '{Name}' - cannot search OpenSubtitles", movie.Name);
            return new List<CachedSubtitle>();
        }

        var languages = GetLanguages();
        _logger.LogInformation("[Mediarow] Subtitles: Searching for movie '{Name}' (IMDB: {ImdbId}), languages: {Languages}",
            movie.Name, imdbId, string.Join(",", languages));

        var results = await _openSubtitlesClient.SearchMovieSubtitlesAsync(imdbId, languages, cancellationToken);
        _logger.LogInformation("[Mediarow] Subtitles: OpenSubtitles returned {Count} results for '{Name}'", results.Count, movie.Name);

        var subtitles = await ProcessSearchResultsAsync(movie.Id, results, languages, cancellationToken);
        _logger.LogInformation("[Mediarow] Subtitles: Processed {Count} subtitle(s) for '{Name}'", subtitles.Count, movie.Name);

        _itemCache.StoreSubtitles(movie.Id, subtitles);
        return subtitles;
    }

    /// <summary>
    /// Fetch and cache subtitles for an episode.
    /// </summary>
    public async Task<List<CachedSubtitle>> FetchEpisodeSubtitlesAsync(
        BaseItemDto episode,
        BaseItemDto? series,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return new List<CachedSubtitle>();
        }

        // Check cache first
        var cached = _itemCache.GetSubtitles(episode.Id);
        if (cached != null)
        {
            _logger.LogDebug("[SubtitleService] Using cached subtitles for episode: {Name}", episode.Name);
            return cached;
        }

        // Get parent IMDB ID from series or episode metadata
        var parentImdbId = series?.ProviderIds?.GetValueOrDefault("Imdb")
            ?? episode.ProviderIds?.GetValueOrDefault("SeriesImdb")
            ?? episode.ProviderIds?.GetValueOrDefault("Imdb");

        if (string.IsNullOrEmpty(parentImdbId))
        {
            _logger.LogDebug("[SubtitleService] No IMDB ID for episode: {Name}", episode.Name);
            return new List<CachedSubtitle>();
        }

        var season = episode.ParentIndexNumber ?? 1;
        var episodeNum = episode.IndexNumber ?? 1;
        var languages = GetLanguages();

        _logger.LogDebug("[SubtitleService] Fetching subtitles for episode: {Name} S{Season}E{Episode} ({ImdbId}), languages: {Languages}",
            episode.Name, season, episodeNum, parentImdbId, string.Join(",", languages));

        var results = await _openSubtitlesClient.SearchEpisodeSubtitlesAsync(
            parentImdbId, season, episodeNum, languages, cancellationToken);

        var subtitles = await ProcessSearchResultsAsync(episode.Id, results, languages, cancellationToken);

        _itemCache.StoreSubtitles(episode.Id, subtitles);
        return subtitles;
    }

    /// <summary>
    /// Process search results and download subtitles for each language.
    /// </summary>
    private async Task<List<CachedSubtitle>> ProcessSearchResultsAsync(
        Guid itemId,
        List<OpenSubtitlesResult> results,
        string[] requestedLanguages,
        CancellationToken cancellationToken)
    {
        var subtitles = new List<CachedSubtitle>();
        var cachePath = GetSubtitleCachePath();
        var maxPerLanguage = Math.Max(1, Config.MaxSubtitlesPerLanguage);

        foreach (var language in requestedLanguages)
        {
            // Find top N subtitles for this language (highest download count, prefer non-machine translated)
            var humanResults = results
                .Where(r => r.Attributes.Language.Equals(language, StringComparison.OrdinalIgnoreCase))
                .Where(r => r.Attributes.MachineTranslated != true)
                .OrderByDescending(r => r.Attributes.DownloadCount)
                .Take(maxPerLanguage)
                .ToList();

            // If we don't have enough human translated, fill with machine translated
            if (humanResults.Count < maxPerLanguage)
            {
                var machineResults = results
                    .Where(r => r.Attributes.Language.Equals(language, StringComparison.OrdinalIgnoreCase))
                    .Where(r => r.Attributes.MachineTranslated == true)
                    .OrderByDescending(r => r.Attributes.DownloadCount)
                    .Take(maxPerLanguage - humanResults.Count)
                    .ToList();
                humanResults.AddRange(machineResults);
            }

            if (humanResults.Count == 0)
            {
                _logger.LogDebug("[SubtitleService] No subtitle found for language: {Language}", language);
                continue;
            }

            // Process each result for this language
            for (var i = 0; i < humanResults.Count; i++)
            {
                var result = humanResults[i];
                if (result.Attributes.Files.Count == 0)
                {
                    continue;
                }

                var fileId = result.Attributes.Files[0].FileId;

                // Use index in filename to support multiple subtitles per language
                var fileName = maxPerLanguage > 1 ? $"{itemId}_{language}_{i}.vtt" : $"{itemId}_{language}.vtt";
                var filePath = Path.Combine(cachePath, fileName);

                // Check if we already have this file cached on disk
                if (File.Exists(filePath))
                {
                    _logger.LogDebug("[SubtitleService] Using cached subtitle file: {Path}", filePath);
                    subtitles.Add(new CachedSubtitle
                    {
                        Language = SubtitleConverter.GetLanguageDisplayName(language) + (i > 0 ? $" ({i + 1})" : ""),
                        LanguageCode = maxPerLanguage > 1 ? $"{language}_{i}" : language,
                        FilePath = filePath,
                        CachedAt = File.GetLastWriteTimeUtc(filePath),
                        HearingImpaired = result.Attributes.HearingImpaired ?? false
                    });
                    continue;
                }

                var srtContent = await _openSubtitlesClient.DownloadSubtitleAsync(fileId, cancellationToken);

                if (string.IsNullOrEmpty(srtContent))
                {
                    _logger.LogInformation("[SubtitleService] Failed to download subtitle file: {FileId}", fileId);
                    continue;
                }

                // Convert SRT to WebVTT
                var vttContent = SubtitleConverter.SrtToWebVtt(srtContent);

                // Save to disk (rejecting symlinks and paths outside the cache directory)
                try
                {
                    if (!IsPathContainedInCache(cachePath, filePath) ||
                        (File.Exists(filePath) && (File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0))
                    {
                        _logger.LogWarning("[SubtitleService] Refused unsafe subtitle write path: {Path}", filePath);
                        continue;
                    }

                    await File.WriteAllTextAsync(filePath, vttContent, cancellationToken);
                    _logger.LogDebug("[SubtitleService] Saved subtitle to: {Path}", filePath);
                    MaybePruneCacheOpportunistically();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[SubtitleService] Failed to save subtitle to: {Path}", filePath);
                    continue;
                }

                subtitles.Add(new CachedSubtitle
                {
                    Language = SubtitleConverter.GetLanguageDisplayName(language) + (i > 0 ? $" ({i + 1})" : ""),
                    LanguageCode = maxPerLanguage > 1 ? $"{language}_{i}" : language,
                    FilePath = filePath,
                    CachedAt = DateTime.UtcNow,
                    HearingImpaired = result.Attributes.HearingImpaired ?? false
                });

                _logger.LogDebug("[SubtitleService] Downloaded and converted subtitle: {Language} ({Index})", language, i + 1);
            }
        }

        return subtitles;
    }

    /// <summary>
    /// Get the WebVTT content for a cached subtitle.
    /// </summary>
    public async Task<string?> GetSubtitleContentAsync(Guid itemId, string languageCode, CancellationToken cancellationToken = default)
    {
        // Only language/region/index tokens are accepted; none can introduce a path separator.
        var match = Regex.Match(languageCode ?? "", @"^(?<language>[A-Za-z]{2,3})(?<region>[-_][A-Za-z]{2,4})?(?<index>_[0-9]{1,6})?$", RegexOptions.CultureInvariant);
        if (string.IsNullOrEmpty(languageCode) || !match.Success) return null;
        _logger.LogDebug("[SubtitleService] GetSubtitleContent request: ItemId={ItemId}, Language={Language}", itemId, languageCode);

        var cachePath = GetSubtitleCachePath();

        // First try the memory cache
        var subtitle = _itemCache.GetSubtitle(itemId, languageCode);
        if (subtitle != null)
        {
            _logger.LogDebug("[SubtitleService] Found subtitle in cache: {FilePath}", subtitle.FilePath);

            var cachedContent = await TryReadSafeSubtitleFileAsync(cachePath, subtitle.FilePath, cancellationToken);
            if (cachedContent != null)
            {
                _logger.LogDebug("[SubtitleService] Serving subtitle from cache: {FilePath}", subtitle.FilePath);
                return cachedContent;
            }

            _logger.LogInformation("[SubtitleService] Cached subtitle file not found or rejected on disk: {Path}", subtitle.FilePath);
        }
        else
        {
            _logger.LogDebug("[SubtitleService] Subtitle not found in memory cache: {ItemId}, {Language}", itemId, languageCode);
        }

        // Fall back to checking disk directly (handles cache expiration)
        var normalizedLanguage = SubtitleConverter.NormalizeLanguageCode(match.Groups["language"].Value) +
            match.Groups["region"].Value.ToLowerInvariant() + match.Groups["index"].Value;
        foreach (var language in new[] { languageCode!.ToLowerInvariant(), normalizedLanguage }.Distinct(StringComparer.Ordinal))
        {
            var expectedFilePath = Path.Combine(cachePath, $"{itemId}_{language}.vtt");
            var diskContent = await TryReadSafeSubtitleFileAsync(cachePath, expectedFilePath, cancellationToken);
            if (diskContent != null) return diskContent;
        }

        _logger.LogDebug("[SubtitleService] Subtitle not found in cache or on disk: {ItemId}, {Language}", itemId, languageCode);
        return null;
    }

    private static bool IsPathContainedInCache(string cacheRoot, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheRoot)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(candidatePath);
        return full.StartsWith(root, comparison);
    }

    private async Task<string?> TryReadSafeSubtitleFileAsync(string cacheRoot, string filePath, CancellationToken cancellationToken)
    {
        if (!IsPathContainedInCache(cacheRoot, filePath) || !File.Exists(filePath))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(filePath);
        try
        {
            if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            {
                _logger.LogWarning("[SubtitleService] Refused symlinked subtitle file: {Path}", fullPath);
                return null;
            }

            var info = new FileInfo(fullPath);
            if (info.Length > MaxSubtitleFileBytes)
            {
                _logger.LogWarning("[SubtitleService] Refused oversized subtitle file ({Size} bytes): {Path}", info.Length, fullPath);
                return null;
            }

            return await File.ReadAllTextAsync(fullPath, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[SubtitleService] Could not read subtitle file ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    private void MaybePruneCacheOpportunistically()
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        var previous = Interlocked.Read(ref _lastPruneUtcTicks);
        if (nowTicks - previous < OpportunisticPruneInterval.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastPruneUtcTicks, nowTicks, previous) == previous)
        {
            PruneCache();
        }
    }

    /// <summary>
    /// Prunes expired (.vtt older than <paramref name="maxAge"/>) and excess oldest subtitle cache files
    /// above <paramref name="maxTotalBytes"/> while refusing symlinks and out-of-root paths.
    /// </summary>
    public int PruneCache(TimeSpan? maxAge = null, long? maxTotalBytes = null, DateTime? utcNow = null)
    {
        var cachePath = GetSubtitleCachePath();
        if (string.IsNullOrWhiteSpace(cachePath) || !Directory.Exists(cachePath))
        {
            return 0;
        }

        try
        {
            if ((File.GetAttributes(cachePath) & FileAttributes.ReparsePoint) != 0)
            {
                return 0;
            }

            var now = utcNow ?? DateTime.UtcNow;
            var cutoff = now - (maxAge ?? DefaultMaxCacheAge);
            var byteCap = Math.Max(0, maxTotalBytes ?? DefaultMaxCacheBytes);
            var kept = new List<(string Path, long Length, DateTime LastWriteUtc)>();
            var deleted = 0;

            foreach (var filePath in Directory.EnumerateFiles(cachePath, "*.vtt", SearchOption.TopDirectoryOnly))
            {
                if (!IsPathContainedInCache(cachePath, filePath))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(filePath);
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if (info.LastWriteTimeUtc < cutoff)
                    {
                        info.Delete();
                        deleted++;
                    }
                    else
                    {
                        kept.Add((info.FullName, info.Length, info.LastWriteTimeUtc));
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            long totalBytes = kept.Sum(entry => entry.Length);
            if (totalBytes > byteCap)
            {
                foreach (var entry in kept.OrderBy(item => item.LastWriteUtc))
                {
                    if (totalBytes <= byteCap)
                    {
                        break;
                    }

                    try
                    {
                        if (!IsPathContainedInCache(cachePath, entry.Path) ||
                            (File.GetAttributes(entry.Path) & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        File.Delete(entry.Path);
                        totalBytes -= entry.Length;
                        deleted++;
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }

            return deleted;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[SubtitleService] Cache prune skipped ({ErrorType})", ex.GetType().Name);
            return 0;
        }
    }
}
