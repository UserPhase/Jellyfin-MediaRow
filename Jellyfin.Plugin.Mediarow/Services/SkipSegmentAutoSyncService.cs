using Jellyfin.Plugin.Mediarow.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Library watcher: queues added/refreshed episodes and movies and, once the library has been quiet for
/// <see cref="QuietPeriod"/> (so provider ids and runtimes have been filled in), fetches their online skip markers
/// and persists them into Jellyfin's MediaSegments table. Items with markers already stored are skipped.
/// </summary>
public sealed class SkipSegmentAutoSyncService(
    ILibraryManager libraryManager,
    SkipSegmentService skipSegments,
    MediarowSegmentStore store,
    ILogger<SkipSegmentAutoSyncService> logger) : IHostedService, IDisposable
{
    private readonly object _lock = new();
    private readonly HashSet<Guid> _pending = [];
    private readonly CancellationTokenSource _stopping = new();
    private Timer? _timer;
    private Task _running = Task.CompletedTask;
    private bool _stopped;

    public PluginConfiguration? Config { get; init; }

    internal TimeSpan QuietPeriod { get; init; } = TimeSpan.FromSeconds(45);

    internal TimeSpan RequestDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    internal int MaxQueuedItems { get; init; } = 2000;

    internal int MaxConsecutiveRateLimits { get; init; } = 3;

    /// <summary>Completes when the batch currently running (if any) finishes (exposed for tests).</summary>
    internal Task Running
    {
        get
        {
            lock (_lock)
            {
                return _running;
            }
        }
    }

    internal int PendingCount
    {
        get
        {
            lock (_lock)
            {
                return _pending.Count;
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemAdded += OnItemChanged;
        libraryManager.ItemUpdated += OnItemChanged;
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemAdded -= OnItemChanged;
        libraryManager.ItemUpdated -= OnItemChanged;
        Task running;
        lock (_lock)
        {
            _stopped = true;
            _pending.Clear();
            _timer?.Dispose();
            _timer = null;
            running = _running;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await running.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        if (e.UpdateReason == ItemUpdateType.ImageUpdate)
        {
            return;
        }

        Enqueue(e.Item);
    }

    /// <summary>Queues an item and (re)starts the quiet-period timer.</summary>
    internal bool Enqueue(BaseItem? item)
    {
        if (item is not (Episode or Movie) || item.Id == Guid.Empty || !IsEnabled())
        {
            return false;
        }

        lock (_lock)
        {
            if (_stopped || (_pending.Count >= MaxQueuedItems && !_pending.Contains(item.Id)))
            {
                // Overflow (e.g. a first full library scan) is left to the daily "Sync Skip Segments" task.
                return false;
            }

            _pending.Add(item.Id);
            _timer ??= new Timer(_ => OnQuiet(), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
            return true;
        }
    }

    private void OnQuiet()
    {
        lock (_lock)
        {
            if (_stopped || _pending.Count == 0)
            {
                return;
            }

            if (!_running.IsCompleted)
            {
                // A batch is still running: try again after another quiet period.
                _timer?.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
                return;
            }

            var batch = _pending.ToArray();
            _pending.Clear();
            _running = Task.Run(() => ProcessAsync(batch, _stopping.Token));
        }
    }

    /// <summary>Fetches and persists markers for the given items (sequential, paced, stops on sustained 429s).</summary>
    internal async Task ProcessAsync(IReadOnlyList<Guid> itemIds, CancellationToken cancellationToken)
    {
        int persisted = 0;
        int rateLimits = 0;
        try
        {
            foreach (var id in itemIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsEnabled())
                {
                    return;
                }

                var item = libraryManager.GetItemById(id);
                var request = SkipSegmentService.BuildRequest(item, libraryManager);
                if (item == null || request == null || !store.CanPersist(item))
                {
                    continue;
                }

                var (own, foreign) = await store.GetPartitionedStoredAsync(item, cancellationToken).ConfigureAwait(false);
                if (MediarowSegmentStore.HasCoreSegments(item, foreign))
                {
                    continue;
                }

                if (own.Count > 0 && !MediarowSegmentStore.NeedsRuntimeReclamp(item, own))
                {
                    continue;
                }

                var result = await skipSegments.WarmSegmentsAsync(request, cancellationToken).ConfigureAwait(false);
                if (result.RateLimited)
                {
                    if (++rateLimits >= MaxConsecutiveRateLimits)
                    {
                        logger.LogWarning("[Mediarow] Pausing automatic skip segment sync after {Count} HTTP 429 responses", rateLimits);
                        return;
                    }

                    continue;
                }

                rateLimits = 0;
                if (await store.PersistAsync(item, result.Segments, cancellationToken).ConfigureAwait(false))
                {
                    persisted++;
                }

                if (!result.FromCache && RequestDelay > TimeSpan.Zero)
                {
                    await Task.Delay(RequestDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning("[Mediarow] Automatic skip segment sync failed ({ErrorType})", ex.GetType().Name);
        }
        finally
        {
            if (persisted > 0)
            {
                logger.LogInformation("[Mediarow] Automatic skip segment sync stored markers for {Count} new item(s)", persisted);
            }
        }
    }

    private bool IsEnabled() =>
        store.IsAvailable &&
        (Config ?? MediarowPlugin.Instance?.Configuration) is { Enabled: true, EnableOnlineSkipSegments: true };

    public void Dispose()
    {
        _timer?.Dispose();
        _stopping.Dispose();
    }
}
