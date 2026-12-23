using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Providers;

/// <summary>
/// Registers Mediarow as a native Jellyfin media segment provider. Jellyfin calls it during library scans and its
/// "Media Segment Scan" task and stores the result in its MediaSegments table under Mediarow's provider id, so
/// markers survive restarts and every client reads them straight from the database.
/// </summary>
public sealed class MediarowSegmentProvider(
    ILibraryManager libraryManager,
    SkipSegmentService skipSegments,
    ILogger<MediarowSegmentProvider> logger) : IMediaSegmentProvider
{
    public PluginConfiguration? Config { get; init; }

    /// <inheritdoc />
    public string Name => MediarowSegmentStore.ProviderName;

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(MediaSegmentGenerationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsEnabled())
        {
            return [];
        }

        // Rows from an earlier scan are kept as they are: no outbound request during a rescan.
        var existing = request.ExistingSegments?.Where(segment => segment != null).ToList();
        if (existing is { Count: > 0 })
        {
            return existing;
        }

        var item = libraryManager.GetItemById(request.ItemId);
        var lookup = SkipSegmentService.BuildRequest(item, libraryManager);
        if (item == null || lookup == null)
        {
            return [];
        }

        try
        {
            var found = await skipSegments.GetSegmentsAsync(lookup, cancellationToken).ConfigureAwait(false);
            return found
                .Select(segment => MediarowSegmentStore.ToStoredDto(item, segment))
                .Where(dto => dto.EndTicks > dto.StartTicks)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("[Mediarow] Segment provider lookup failed for {ItemId} ({ErrorType})", request.ItemId, ex.GetType().Name);
            return [];
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item) =>
        ValueTask.FromResult(IsEnabled() && SkipSegmentService.BuildRequest(item, libraryManager) != null);

    /// <inheritdoc />
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken) =>
        // Nothing is extracted locally; Jellyfin removes the item's MediaSegments rows itself.
        Task.CompletedTask;

    private bool IsEnabled() =>
        (Config ?? MediarowPlugin.Instance?.Configuration) is { Enabled: true, EnableOnlineSkipSegments: true };
}
