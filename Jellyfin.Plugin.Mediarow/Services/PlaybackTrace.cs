using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Correlates the separate requests of one playback start (resolve, PlaybackInfo, stream open, relay, playback start)
/// under a short play ID so their Debug timings can be joined. Holds only IDs and timestamps, never URLs.
/// </summary>
public static class PlaybackTrace
{
    /// <summary>Request/response header carrying the play ID.</summary>
    public const string HeaderName = "X-Mediarow-Play-Id";

    internal const int MaxEntries = 512;
    internal static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(10);

    private const string ItemsKey = "Mediarow.PlayId";
    private static readonly ConcurrentDictionary<Guid, Entry> ByItem = new();

    private sealed record Entry(string PlayId, long Created, long PlaybackInfoAt);

    /// <summary>Returns the play ID of the current request (client header, then the item's recent play, then a new ID).</summary>
    public static string ForRequest(HttpContext? context, Guid itemId = default)
    {
        if (context?.Items.TryGetValue(ItemsKey, out var cached) == true && cached is string existing)
        {
            return existing;
        }

        var playId = Sanitize(context?.Request.Headers[HeaderName].ToString())
            ?? (itemId != Guid.Empty ? Recall(itemId) : null)
            ?? NewId();
        if (context != null)
        {
            context.Items[ItemsKey] = playId;
            if (!context.Response.HasStarted)
            {
                context.Response.Headers[HeaderName] = playId;
            }
        }

        return playId;
    }

    /// <summary>Associates a play ID with an item so later requests for that item log the same ID.</summary>
    public static void Remember(Guid itemId, string playId, bool playbackInfo = false)
    {
        if (itemId == Guid.Empty || string.IsNullOrEmpty(playId))
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        ByItem.AddOrUpdate(
            itemId,
            _ => new Entry(playId, now, playbackInfo ? now : 0),
            (_, previous) => new Entry(playId, now, playbackInfo ? now : previous.PlayId == playId ? previous.PlaybackInfoAt : 0));
        if (ByItem.Count > MaxEntries)
        {
            Prune();
        }
    }

    /// <summary>Returns the recent play ID for an item, or null.</summary>
    public static string? Recall(Guid itemId)
        => ByItem.TryGetValue(itemId, out var entry) && Stopwatch.GetElapsedTime(entry.Created) < EntryLifetime ? entry.PlayId : null;

    /// <summary>Milliseconds since the item's last PlaybackInfo response, or null when unknown.</summary>
    public static double? SincePlaybackInfoMs(Guid itemId)
        => ByItem.TryGetValue(itemId, out var entry) && entry.PlaybackInfoAt != 0 && Stopwatch.GetElapsedTime(entry.Created) < EntryLifetime
            ? Stopwatch.GetElapsedTime(entry.PlaybackInfoAt).TotalMilliseconds
            : null;

    /// <summary>Appends a Server-Timing metric so browser developer tools show the server-side stage duration.</summary>
    public static void AddServerTiming(HttpContext? context, string metric, double elapsedMs)
    {
        if (context == null || context.Response.HasStarted)
        {
            return;
        }

        context.Response.Headers.Append("Server-Timing", FormattableString.Invariant($"{metric};dur={elapsedMs:F1}"));
    }

    internal static string? Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32)
        {
            return null;
        }

        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                return null;
            }
        }

        return value;
    }

    internal static void Reset() => ByItem.Clear();

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];

    private static void Prune()
    {
        foreach (var pair in ByItem)
        {
            if (Stopwatch.GetElapsedTime(pair.Value.Created) >= EntryLifetime)
            {
                ByItem.TryRemove(pair);
            }
        }

        // Still over the cap: drop the oldest entries.
        var excess = ByItem.Count - MaxEntries;
        if (excess > 0)
        {
            foreach (var pair in ByItem.OrderBy(pair => pair.Value.Created).Take(excess))
            {
                ByItem.TryRemove(pair);
            }
        }
    }
}
