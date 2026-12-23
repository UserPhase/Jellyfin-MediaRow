using Jellyfin.Plugin.Mediarow.Filters;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Automatically un-hides items from per-user Continue Watching / Next Up hide lists when
/// playback starts on any Jellyfin client (Web, Android TV, Swiftfin, Findroid).
/// </summary>
public sealed class HomeRowPlaybackStartConsumer(
    UserPreferenceStore preferenceStore,
    VirtualResumeTracker resumeTracker,
    ILibraryManager libraryManager,
    ILogger<HomeRowPlaybackStartConsumer> logger) : IEventConsumer<PlaybackStartEventArgs>
{
    public Task OnEvent(PlaybackStartEventArgs eventArgs)
    {
        if (MediarowPlugin.Instance?.Configuration is { Enabled: false } || eventArgs?.Item == null)
        {
            return Task.CompletedTask;
        }

        Guid userId = eventArgs.Session?.UserId ?? Guid.Empty;
        if (userId == Guid.Empty && eventArgs.Users is { Count: > 0 })
        {
            userId = eventArgs.Users[0].Id;
        }

        if (userId == Guid.Empty)
        {
            return Task.CompletedTask;
        }

        try
        {
            var item = eventArgs.Item;
            var unhideIds = new List<Guid> { item.Id };
            if (item is Episode episode && episode.SeriesId != Guid.Empty)
            {
                unhideIds.Add(episode.SeriesId);
                var hiddenNextUp = preferenceStore.Get(userId).HiddenNextUpIds;
                if (hiddenNextUp != null && hiddenNextUp.Count > 0)
                {
                    foreach (Guid hiddenId in hiddenNextUp)
                    {
                        if (libraryManager.GetItemById(hiddenId) is Episode hiddenEpisode &&
                            hiddenEpisode.SeriesId == episode.SeriesId)
                        {
                            unhideIds.Add(hiddenId);
                        }
                    }
                }
            }

            preferenceStore.UnhideContinueWatching(userId, unhideIds);
            preferenceStore.UnhideNextUp(userId, unhideIds);

            if (resumeTracker.HasActiveDismissals(userId))
            {
                var identity = VirtualPlaybackProgressFilter.BuildNativeIdentity(item, libraryManager);
                resumeTracker.ClearDismissal(userId, item.Id, identity);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug("[Mediarow] Could not clear home row hide state on playback start ({ErrorType})", ex.GetType().Name);
        }

        return Task.CompletedTask;
    }
}
