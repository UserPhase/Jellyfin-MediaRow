using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.ScheduledTasks;

/// <summary>
/// Periodically pre-warms online intro, recap, and credits skip segments for eligible persisted
/// episodes that do not already have local markers (e.g., from Intro Skipper).
/// </summary>
public sealed class SyncSkipSegmentsTask(
    ILibraryManager libraryManager,
    SkipSegmentService skipSegments,
    ILogger<SyncSkipSegmentsTask> logger,
    IMediaSegmentManager? mediaSegmentManager = null,
    MediarowSegmentStore? store = null) : IScheduledTask
{
    private readonly SemaphoreSlim _runLock = new(1, 1);

    public PluginConfiguration? Config { get; init; }

    internal int MaxConcurrency { get; init; } = 2;

    internal TimeSpan RequestDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    internal TimeSpan RateLimitBackoff { get; init; } = TimeSpan.FromSeconds(10);

    internal int MaxConsecutiveRateLimits { get; init; } = 3;

    /// <inheritdoc />
    public string Key => "MediarowSkipSegmentsSync";

    /// <inheritdoc />
    public string Name => "Mediarow: Sync Skip Segments";

    /// <inheritdoc />
    public string Description => "Fetches online intro, recap, credits and preview skip segments for eligible library episodes and movies without existing markers, and stores them in Jellyfin's media segment database.";

    /// <inheritdoc />
    public string Category => "Mediarow";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!await _runLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            logger.LogDebug("[Mediarow] Skip segment sync is already running");
            return;
        }

        try
        {
            var config = Config ?? MediarowPlugin.Instance?.Configuration;
            if (config is not { Enabled: true, EnableOnlineSkipSegments: true })
            {
                logger.LogDebug("[Mediarow] Online skip segment sync skipped because plugin or online skip segments are disabled");
                progress.Report(100);
                return;
            }

            var episodes = libraryManager.GetItemsResult(new InternalItemsQuery
            {
                Recursive = true,
                IncludeItemTypes = [BaseItemKind.Episode, BaseItemKind.Movie]
            }).Items.Where(item => item is Episode or Movie).ToArray();

            if (episodes.Length == 0)
            {
                progress.Report(100);
                return;
            }

            var seriesCache = new Dictionary<Guid, Series?>();
            var eligible = new List<(BaseItem Episode, SkipSegmentRequest Request)>();
            foreach (var item in episodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SkipSegmentRequest? request;
                if (item is Episode episode)
                {
                    if (BaseItem.FileSystem != null && episode.IsMissingEpisode)
                    {
                        continue;
                    }

                    request = SkipSegmentService.BuildRequest(episode, ResolveSeries(episode, seriesCache));
                }
                else
                {
                    request = SkipSegmentService.BuildRequest((Movie)item);
                }

                if (request != null)
                {
                    eligible.Add((item, request));
                }
            }

            if (eligible.Count == 0)
            {
                progress.Report(100);
                return;
            }

            int total = eligible.Count;
            int processed = 0;
            int warmed = 0;
            int skippedLocal = 0;
            int skippedCached = 0;
            int persisted = 0;
            int consecutiveRateLimits = 0;
            int rateLimitAborted = 0;

            using var rateLimitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var parallelism = Math.Max(1, MaxConcurrency);
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = rateLimitCts.Token
            };

            try
            {
                await Parallel.ForEachAsync(eligible, parallelOptions, async (entry, ct) =>
                {
                    ct.ThrowIfCancellationRequested();

                    if (await HasCoreLocalSegmentsAsync(entry.Episode).ConfigureAwait(false))
                    {
                        Interlocked.Increment(ref skippedLocal);
                        ReportProgress(progress, Interlocked.Increment(ref processed), total);
                        return;
                    }

                    bool persist = store?.CanPersist(entry.Episode) == true;
                    if (!persist && skipSegments.IsCached(entry.Request))
                    {
                        Interlocked.Increment(ref skippedCached);
                        ReportProgress(progress, Interlocked.Increment(ref processed), total);
                        return;
                    }

                    var result = await skipSegments.WarmSegmentsAsync(entry.Request, ct).ConfigureAwait(false);
                    if (persist && !result.RateLimited && result.Segments.Count > 0 &&
                        await store!.PersistAsync(entry.Episode, result.Segments, ct).ConfigureAwait(false))
                    {
                        Interlocked.Increment(ref persisted);
                    }

                    if (result.FromCache)
                    {
                        Interlocked.Increment(ref skippedCached);
                    }
                    if (result.RateLimited)
                    {
                        int streak = Interlocked.Increment(ref consecutiveRateLimits);
                        if (streak >= MaxConsecutiveRateLimits)
                        {
                            if (Interlocked.Exchange(ref rateLimitAborted, 1) == 0)
                            {
                                logger.LogWarning("[Mediarow] Stopping skip segment sync early after {Count} consecutive HTTP 429 rate-limit responses", streak);
                                rateLimitCts.Cancel();
                            }
                        }
                        else if (RateLimitBackoff > TimeSpan.Zero)
                        {
                            await Task.Delay(RateLimitBackoff, ct).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        Interlocked.Exchange(ref consecutiveRateLimits, 0);
                        if (!result.FromCache)
                        {
                            Interlocked.Increment(ref warmed);
                            if (RequestDelay > TimeSpan.Zero)
                            {
                                await Task.Delay(RequestDelay, ct).ConfigureAwait(false);
                            }
                        }
                    }

                    ReportProgress(progress, Interlocked.Increment(ref processed), total);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref rateLimitAborted) == 1)
            {
                // Stopped gracefully due to sustained external rate limiting; preserve partial warm-up progress.
            }

            logger.LogInformation(
                "[Mediarow] Skip segment sync finished: eligible={Eligible}, warmed={Warmed}, persisted={Persisted}, skippedLocal={SkippedLocal}, skippedCached={SkippedCached}, rateLimitedStop={RateLimitedStop}",
                total, warmed, persisted, skippedLocal, skippedCached, rateLimitAborted == 1);
            progress.Report(100);
        }
        finally
        {
            _runLock.Release();
        }
    }

    private Series? ResolveSeries(Episode episode, Dictionary<Guid, Series?> cache)
    {
        if (episode.SeriesId != Guid.Empty)
        {
            if (cache.TryGetValue(episode.SeriesId, out var cached))
            {
                return cached;
            }

            var resolved = libraryManager.GetItemById(episode.SeriesId) as Series ?? episode.Series;
            cache[episode.SeriesId] = resolved;
            return resolved;
        }

        return episode.Series;
    }

    private async Task<bool> HasCoreLocalSegmentsAsync(BaseItem episode)
    {
        if (store is { IsAvailable: true })
        {
            var (own, foreign) = await store.GetPartitionedStoredAsync(episode).ConfigureAwait(false);
            if (MediarowSegmentStore.HasCoreSegments(episode, foreign))
            {
                return true;
            }

            if (own.Count > 0 && !MediarowSegmentStore.NeedsRuntimeReclamp(episode, own))
            {
                return true;
            }

            return false;
        }

        if (mediaSegmentManager == null)
        {
            return false;
        }

        try
        {
            if (!mediaSegmentManager.HasSegments(episode.Id))
            {
                return false;
            }

            var libraryOptions = libraryManager.GetLibraryOptions(episode) ?? new MediaBrowser.Model.Configuration.LibraryOptions();
            var existing = await mediaSegmentManager.GetSegmentsAsync(episode, null, libraryOptions, false).ConfigureAwait(false);
            if (existing == null)
            {
                return false;
            }

            var list = existing.ToList();
            // Already stored by Mediarow, or the core markers come from another provider (e.g. Intro Skipper).
            return list.Any(MediarowSegmentStore.IsOwnSegment) || MediarowSegmentStore.HasCoreSegments(episode, list);
        }
        catch (Exception ex)
        {
            logger.LogDebug("[Mediarow] Could not inspect local media segments for episode {ItemId} ({ErrorType})", episode.Id, ex.GetType().Name);
            return false;
        }
    }

    private static void ReportProgress(IProgress<double> progress, int completed, int total)
    {
        if (total > 0)
        {
            progress.Report(Math.Min(100d, completed * 100d / total));
        }
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(24).Ticks
            }
        ];
    }
}
