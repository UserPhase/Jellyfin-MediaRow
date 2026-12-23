using System.Collections.Concurrent;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Prunes deleted library items from every user's hidden Continue Watching and Next Up lists off-thread in batches,
/// so deleting a series or movie does not leave orphan IDs behind or block Jellyfin's library scan thread.
/// </summary>
public sealed class HomeRowOrphanPruneService(
    ILibraryManager libraryManager,
    UserPreferenceStore preferenceStore,
    ILogger<HomeRowOrphanPruneService> logger) : IHostedService
{
    private readonly ConcurrentQueue<Guid> _pending = new();
    private readonly object _passLock = new();
    private int _drainScheduled;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemRemoved += OnItemRemoved;
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemRemoved -= OnItemRemoved;
        var finalPass = Task.Run(RunPass);
        try
        {
            await finalPass.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Host shutdown deadline elapsed; pass completes in background.
        }
    }

    internal void EnqueueRemoved(Guid itemId)
    {
        if (itemId == Guid.Empty)
        {
            return;
        }

        _pending.Enqueue(itemId);
        if (Interlocked.CompareExchange(ref _drainScheduled, 1, 0) == 0)
        {
            _ = Task.Run(Drain);
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (e?.Item is { Id: var id } && id != Guid.Empty)
        {
            EnqueueRemoved(id);
        }
    }

    private void Drain()
    {
        do
        {
            try
            {
                RunPass();
            }
            finally
            {
                Interlocked.Exchange(ref _drainScheduled, 0);
            }
        }
        while (!_pending.IsEmpty && Interlocked.CompareExchange(ref _drainScheduled, 1, 0) == 0);
    }

    internal int RunPass()
    {
        lock (_passLock)
        {
            HashSet<Guid>? removed = null;
            while (_pending.TryDequeue(out Guid id))
            {
                (removed ??= []).Add(id);
            }

            if (removed == null)
            {
                return 0;
            }

            try
            {
                int pruned = preferenceStore.RemoveHiddenIdsForAllUsers(removed);
                if (pruned > 0)
                {
                    logger.LogDebug("[Mediarow] Pruned {Count} orphan hidden home-row ID(s) across {Items} deleted item(s)", pruned, removed.Count);
                }

                return pruned;
            }
            catch (Exception ex)
            {
                logger.LogWarning("[Mediarow] Failed pruning orphan hidden home-row IDs ({ErrorType})", ex.GetType().Name);
                return 0;
            }
        }
    }
}
