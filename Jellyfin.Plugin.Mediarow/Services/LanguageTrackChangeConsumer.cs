using System.Collections.Concurrent;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.Providers;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Watches playback progress for track changes the user makes during an episode and remembers them for the series.
/// </summary>
public sealed class LanguageTrackChangeConsumer(
    IMemoryCache cache,
    IMediaSourceManager mediaSourceManager,
    ILogger<LanguageTrackChangeConsumer> logger,
    DynamicAioStreamsMediaSourceProvider? nativeAioProvider = null) : IEventConsumer<PlaybackProgressEventArgs>, IEventConsumer<PlaybackStopEventArgs>
{
    // Consumers are scoped, so the last seen tracks per session live in a static map.
    private static readonly ConcurrentDictionary<string, PlayedTracks> LastSeen = new();

    public static readonly TimeSpan SessionStaleness = TimeSpan.FromHours(24);
    private const int PruneTriggerThreshold = 64;

    internal static int TrackedSessionCount => LastSeen.Count;

    internal static void ClearTrackedSessions() => LastSeen.Clear();

    public static int PruneStaleSessions(DateTimeOffset? now = null)
    {
        var cutoff = (now ?? TimeProvider.System.GetUtcNow()) - SessionStaleness;
        var removed = 0;
        foreach (var pair in LastSeen)
        {
            if (pair.Value.LastUpdatedUtc < cutoff && LastSeen.TryRemove(pair.Key, out _))
            {
                removed++;
            }
        }

        return removed;
    }

    public PluginConfiguration? Config { get; init; }

    public Action? SaveConfiguration { get; init; } = () => MediarowPlugin.Instance?.SaveConfiguration();

    /// <summary>
    /// Ignores track transitions during initial player startup so automated switches from companion plugins
    /// (such as Language Failover) are not misrecorded as manual series overrides.
    /// </summary>
    public TimeSpan StartupGrace { get; init; } = TimeSpan.FromSeconds(5);

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public Task OnEvent(PlaybackProgressEventArgs eventArgs)
    {
        var config = Config ?? MediarowPlugin.Instance?.Configuration;
        if (config is not { Enabled: true } || eventArgs.Item is not Episode episode)
        {
            return Task.CompletedTask;
        }

        // Near the end of an episode (within 3 minutes of credits/Up Next), warm the next episode's stream list
        // so long episodes still hit the 5-minute AIOStreams cache on auto-advance.
        if (nativeAioProvider != null &&
            episode.RunTimeTicks is > 0 and var runtime &&
            eventArgs.PlaybackPositionTicks is > 0 and var position &&
            runtime - position <= TimeSpan.FromMinutes(3).Ticks)
        {
            nativeAioProvider.PrefetchNextEpisodeStreams(episode);
        }

        if (eventArgs.Session?.PlayState is not { } state || eventArgs.Users is not { Count: > 0 })
        {
            return Task.CompletedTask;
        }

        var userId = eventArgs.Users[0].Id;
        if (TrackLanguageSelector.FindUser(config, userId) is not { RememberSeriesChoices: true })
        {
            return Task.CompletedTask;
        }

        var now = Clock.GetUtcNow();
        if (LastSeen.Count > PruneTriggerThreshold)
        {
            PruneStaleSessions(now);
        }

        var key = eventArgs.Session.Id;
        if (!LastSeen.TryGetValue(key, out var previous) || previous.ItemId != episode.Id)
        {
            LastSeen[key] = new PlayedTracks(episode.Id, state.AudioStreamIndex, state.SubtitleStreamIndex ?? TrackLanguageSelector.SubtitlesOff, now, now);
            return Task.CompletedTask;
        }

        var current = new PlayedTracks(episode.Id, state.AudioStreamIndex, state.SubtitleStreamIndex ?? TrackLanguageSelector.SubtitlesOff, previous.FirstSeenUtc, now);
        LastSeen[key] = current;

        if (now - previous.FirstSeenUtc < StartupGrace)
        {
            return Task.CompletedTask;
        }

        // A switch onto the track Mediarow chose is the start-up correction, not a user choice.
        cache.TryGetValue<TrackDecision>(TrackDecision.CacheKey(userId, episode.Id, config.PlaybackLanguageScope), out var decision);
        var audioChanged = current.Audio is not null && previous.Audio != current.Audio && current.Audio != decision?.AudioStreamIndex;
        var subtitleChanged = previous.Subtitle != current.Subtitle &&
            current.Subtitle != (decision?.SubtitleStreamIndex ?? TrackLanguageSelector.SubtitlesOff);
        if (!audioChanged && !subtitleChanged)
        {
            return Task.CompletedTask;
        }

        var streams = decision?.Streams is { Count: > 0 } known ? known : mediaSourceManager.GetMediaStreams(episode.Id);
        bool remembered;
        lock (LanguagePreferenceFilter.ConfigSaveLock)
        {
            remembered = SeriesLanguageMemory.Remember(config, userId, episode, streams, current.Audio, current.Subtitle, audioChanged, subtitleChanged);
            if (remembered)
            {
                SaveConfiguration?.Invoke();
            }
        }

        if (remembered)
        {
            logger.LogInformation("[Mediarow] Remembered track change for {Series}", episode.SeriesName);
        }

        return Task.CompletedTask;
    }

    public Task OnEvent(PlaybackStopEventArgs eventArgs)
    {
        if (eventArgs.Session?.Id is { } id)
        {
            LastSeen.TryRemove(id, out _);
        }

        return Task.CompletedTask;
    }

    private sealed record PlayedTracks(Guid ItemId, int? Audio, int Subtitle, DateTimeOffset FirstSeenUtc, DateTimeOffset LastUpdatedUtc);
}
