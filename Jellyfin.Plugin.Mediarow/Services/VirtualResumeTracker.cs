using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.HomeScreen;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>Owns per-user resume positions and snapshots in a single atomically replaced document.</summary>
public sealed class VirtualResumeTracker
{
    private const int MaxDismissalsPerUser = 128;

    private readonly ILogger<VirtualResumeTracker> _logger;
    private readonly string _directory;
    private readonly object _lock = new();
    private readonly object _ioLock = new();
    private readonly Dictionary<string, Dictionary<string, Entry>> _state;
    private readonly Dictionary<string, List<DismissalEntry>> _dismissals = new(StringComparer.OrdinalIgnoreCase);
    private long _stateVersion;
    private long _flushedVersion;
    private bool _flushScheduled;
    private string StoragePath => Path.Combine(_directory, "virtual-resume-state.json");

    internal TimeSpan FlushDebounceDelay { get; init; } = TimeSpan.FromSeconds(15);

    internal TimeSpan DismissalSuppressionWindow { get; init; } = TimeSpan.FromMinutes(2);

    private readonly record struct PendingSnapshot(long Version, byte[] Payload);

    private sealed class DismissalEntry
    {
        public Guid ItemId { get; init; }
        public HashSet<Guid> RelatedIds { get; init; } = new();
        public BaseItemDto? Identity { get; init; }
        public DateTime ExpiresAtUtc { get; set; }
    }

    private sealed class Entry
    {
        public BaseItemDto? Item { get; set; }
        public long PositionTicks { get; set; }
        public DateTime LastPlayedDate { get; set; }
    }

    public VirtualResumeTracker(IApplicationPaths applicationPaths, ILogger<VirtualResumeTracker> logger)
    {
        _logger = logger;
        _directory = Path.Combine(applicationPaths.PluginConfigurationsPath, "Jellyfin.Plugin.Mediarow");
        _state = Load();
    }

    public bool HasTrackedItems(Guid userId)
    {
        if (userId == Guid.Empty) return false;
        lock (_lock)
        {
            return _state.TryGetValue(userId.ToString("N"), out var items) && items.Count > 0;
        }
    }

    public bool HasActiveDismissals(Guid userId)
    {
        if (userId == Guid.Empty) return false;
        lock (_lock)
        {
            return PruneAndGetDismissalsLocked(userId, DateTime.UtcNow) is { Count: > 0 };
        }
    }

    public void SaveResumeTicks(Guid userId, Guid itemId, long playbackPositionTicks, bool flushImmediately = true)
    {
        if (userId == Guid.Empty || itemId == Guid.Empty) return;
        PendingSnapshot? pending;
        lock (_lock)
        {
            if (playbackPositionTicks <= 0)
            {
                pending = RemoveCoreLocked(userId, itemId);
            }
            else
            {
                var items = GetOrCreate(userId);
                var key = itemId.ToString("N");
                items.TryGetValue(key, out var existing);
                var entry = new Entry { Item = existing?.Item, PositionTicks = playbackPositionTicks, LastPlayedDate = DateTime.UtcNow };
                if (entry.Item != null) entry.Item = WithUserData(entry.Item, UserData(itemId, entry));
                items[key] = entry;
                pending = PreparePersistenceLocked(flushImmediately);
            }
        }

        if (pending is { } snapshot)
        {
            WriteSnapshot(snapshot.Version, snapshot.Payload);
        }
    }

    public void SaveResumeItem(Guid userId, BaseItemDto item, long playbackPositionTicks, bool flushImmediately = true)
    {
        if (userId == Guid.Empty || item.Id == Guid.Empty) return;
        PendingSnapshot? pending;
        lock (_lock)
        {
            if (playbackPositionTicks <= 0)
            {
                pending = RemoveCoreLocked(userId, item.Id);
            }
            else
            {
                var entry = new Entry { PositionTicks = playbackPositionTicks, LastPlayedDate = DateTime.UtcNow };
                entry.Item = ForUser(item, UserData(item.Id, entry));
                GetOrCreate(userId)[item.Id.ToString("N")] = entry;
                pending = PreparePersistenceLocked(flushImmediately);
            }
        }

        if (pending is { } snapshot)
        {
            WriteSnapshot(snapshot.Version, snapshot.Payload);
        }
    }

    public void RemoveResumeItem(Guid userId, Guid itemId)
    {
        PendingSnapshot? pending;
        lock (_lock) pending = RemoveCoreLocked(userId, itemId);
        if (pending is { } snapshot)
        {
            WriteSnapshot(snapshot.Version, snapshot.Payload);
        }
    }

    /// <summary>Finds this account's copies of a title, including its former virtual identity.</summary>
    public IReadOnlyList<Guid> GetMatchingItemIds(Guid userId, BaseItemDto identity)
    {
        lock (_lock)
        {
            if (!_state.TryGetValue(userId.ToString("N"), out var items)) return Array.Empty<Guid>();
            return GetMatchingItemIdsLocked(items, identity);
        }
    }

    private static Guid[] GetMatchingItemIdsLocked(Dictionary<string, Entry> items, BaseItemDto identity) =>
        items.Where(pair => Guid.TryParse(pair.Key, out var id) &&
                (id == identity.Id || pair.Value.Item is { } saved && SameTitle(saved, identity)))
            .Select(pair => Guid.Parse(pair.Key)).ToArray();

    /// <summary>
    /// Removes the item (and any cross-import equivalents) from this user's Continue Watching state,
    /// flushes the change to disk immediately, and suppresses trailing progress/stop reports briefly.
    /// </summary>
    public void DismissResumeItems(Guid userId, Guid itemId, BaseItemDto? identity = null, IEnumerable<Guid>? relatedItemIds = null)
    {
        if (userId == Guid.Empty || itemId == Guid.Empty) return;
        PendingSnapshot? pending = null;
        lock (_lock)
        {
            var idsToRemove = new HashSet<Guid> { itemId };
            if (relatedItemIds != null)
            {
                foreach (Guid relatedId in relatedItemIds)
                {
                    if (relatedId != Guid.Empty) idsToRemove.Add(relatedId);
                }
            }

            BaseItemDto? effectiveIdentity = identity;
            if (_state.TryGetValue(userId.ToString("N"), out var items))
            {
                if (effectiveIdentity == null && items.TryGetValue(itemId.ToString("N"), out var existing) && existing.Item != null)
                {
                    effectiveIdentity = existing.Item;
                }

                if (effectiveIdentity != null)
                {
                    foreach (Guid matched in GetMatchingItemIdsLocked(items, effectiveIdentity))
                    {
                        idsToRemove.Add(matched);
                    }
                }

                bool changed = false;
                foreach (Guid id in idsToRemove)
                {
                    changed |= items.Remove(id.ToString("N"));
                }

                if (changed)
                {
                    if (items.Count == 0) _state.Remove(userId.ToString("N"));
                    pending = PreparePersistenceLocked(flushImmediately: true);
                }
            }

            RecordDismissalLocked(userId, itemId, idsToRemove, effectiveIdentity);
        }

        if (pending is { } snapshot)
        {
            WriteSnapshot(snapshot.Version, snapshot.Payload);
        }
    }

    public bool IsRecentlyDismissed(Guid userId, Guid itemId, BaseItemDto? identity = null)
    {
        if (userId == Guid.Empty) return false;
        lock (_lock)
        {
            var list = PruneAndGetDismissalsLocked(userId, DateTime.UtcNow);
            if (list == null) return false;
            foreach (var entry in list)
            {
                if (MatchesDismissal(entry, itemId, identity)) return true;
            }
            return false;
        }
    }

    public void ClearDismissal(Guid userId, Guid itemId, BaseItemDto? identity = null)
    {
        if (userId == Guid.Empty) return;
        lock (_lock)
        {
            var list = PruneAndGetDismissalsLocked(userId, DateTime.UtcNow);
            if (list == null) return;
            list.RemoveAll(entry => MatchesDismissal(entry, itemId, identity));
            if (list.Count == 0) _dismissals.Remove(userId.ToString("N"));
        }
    }

    public void RemoveResumeItems(Guid userId, IEnumerable<Guid> itemIds)
    {
        PendingSnapshot? pending = null;
        lock (_lock)
        {
            if (!_state.TryGetValue(userId.ToString("N"), out var items)) return;
            bool changed = false;
            foreach (Guid id in itemIds) changed |= items.Remove(id.ToString("N"));
            if (!changed) return;
            if (items.Count == 0) _state.Remove(userId.ToString("N"));
            pending = PreparePersistenceLocked(flushImmediately: true);
        }

        if (pending is { } snapshot)
        {
            WriteSnapshot(snapshot.Version, snapshot.Payload);
        }
    }

    public void UpdateResumeItems(Guid userId, IEnumerable<Guid> itemIds, long playbackPositionTicks, bool flushImmediately = true)
    {
        if (playbackPositionTicks <= 0) { RemoveResumeItems(userId, itemIds); return; }
        PendingSnapshot? pending = null;
        lock (_lock)
        {
            bool changed = false;
            foreach (Guid id in itemIds)
            {
                var entry = Find(userId, id);
                if (entry == null) continue;
                entry.PositionTicks = playbackPositionTicks;
                entry.LastPlayedDate = DateTime.UtcNow;
                if (entry.Item != null) entry.Item = WithUserData(entry.Item, UserData(id, entry));
                changed = true;
            }
            if (changed) pending = PreparePersistenceLocked(flushImmediately);
        }

        if (pending is { } snapshot)
        {
            WriteSnapshot(snapshot.Version, snapshot.Payload);
        }
    }

    private static bool SameTitle(BaseItemDto left, BaseItemDto right)
    {
        if (left.Type != right.Type) return false;
        bool ProviderMatches(params string[] names) => names.Any(name =>
            left.ProviderIds?.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is string a &&
            right.ProviderIds?.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is string b &&
            !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase));

        if (left.Type is BaseItemKind.Movie or BaseItemKind.Series)
            return ProviderMatches("Imdb", "Tmdb", "Tvdb", "AniList");
        if (left.Type != BaseItemKind.Episode) return false;
        // Episode-specific IDs are safe across imports. An IMDb series ID alone must never
        // cause completion of one episode to clear a sibling episode's progress.
        if (ProviderMatches("Tvdb", "Tmdb", "Stremio")) return true;
        return left.ParentIndexNumber is >= 0 && left.IndexNumber is > 0 &&
            left.ParentIndexNumber == right.ParentIndexNumber && left.IndexNumber == right.IndexNumber &&
            (left.SeriesId is { } series && series != Guid.Empty && left.SeriesId == right.SeriesId ||
                ProviderMatches("SeriesImdb", "SeriesTmdb", "SeriesTvdb", "SeriesAniList"));
    }

    private PendingSnapshot? RemoveCoreLocked(Guid userId, Guid itemId)
    {
        if (!_state.TryGetValue(userId.ToString("N"), out var items) || !items.Remove(itemId.ToString("N"))) return null;
        if (items.Count == 0) _state.Remove(userId.ToString("N"));
        return PreparePersistenceLocked(flushImmediately: true); // Position and snapshot disappear in the same durable replacement.
    }

    public long GetResumeTicks(Guid userId, Guid itemId)
    {
        lock (_lock) return Find(userId, itemId)?.PositionTicks ?? 0;
    }

    public BaseItemDto? GetTrackedItem(Guid userId, Guid itemId)
    {
        lock (_lock)
        {
            var entry = Find(userId, itemId);
            return entry?.Item == null ? null : ForUser(entry.Item, UserData(itemId, entry));
        }
    }

    public IReadOnlyDictionary<Guid, long> GetResumeTicksForUser(Guid userId)
    {
        lock (_lock) return _state.TryGetValue(userId.ToString("N"), out var items)
            ? items.Where(pair => pair.Value.PositionTicks > 0 && Guid.TryParse(pair.Key, out _))
                .ToDictionary(pair => Guid.Parse(pair.Key), pair => pair.Value.PositionTicks)
            : new Dictionary<Guid, long>();
    }

    public UserItemDataDto? GetUserData(Guid userId, Guid itemId)
    {
        lock (_lock)
        {
            var entry = Find(userId, itemId);
            return entry?.PositionTicks > 0 ? UserData(itemId, entry) : null;
        }
    }

    public IReadOnlyList<VirtualResumeItem> GetTrackedItemSnapshots(Guid userId)
    {
        lock (_lock) return _state.TryGetValue(userId.ToString("N"), out var items)
            ? items.Values.Where(entry => entry.Item != null && entry.PositionTicks > 0)
                .OrderByDescending(entry => entry.LastPlayedDate).Select(entry => new VirtualResumeItem
                {
                    Item = ForUser(entry.Item!, UserData(entry.Item!.Id, entry)),
                    PlaybackPositionTicks = entry.PositionTicks, LastPlayedDate = entry.LastPlayedDate
                }).ToArray()
            : Array.Empty<VirtualResumeItem>();
    }

    private Entry? Find(Guid userId, Guid itemId) =>
        _state.TryGetValue(userId.ToString("N"), out var items) && items.TryGetValue(itemId.ToString("N"), out var entry) ? entry : null;

    private Dictionary<string, Entry> GetOrCreate(Guid userId)
    {
        var key = userId.ToString("N");
        if (!_state.TryGetValue(key, out var items)) _state[key] = items = new(StringComparer.OrdinalIgnoreCase);
        return items;
    }

    private List<DismissalEntry>? PruneAndGetDismissalsLocked(Guid userId, DateTime nowUtc)
    {
        var key = userId.ToString("N");
        if (!_dismissals.TryGetValue(key, out var list)) return null;
        list.RemoveAll(entry => entry.ExpiresAtUtc <= nowUtc);
        if (list.Count == 0)
        {
            _dismissals.Remove(key);
            return null;
        }
        return list;
    }

    private void RecordDismissalLocked(Guid userId, Guid itemId, HashSet<Guid> relatedIds, BaseItemDto? identity)
    {
        if (DismissalSuppressionWindow <= TimeSpan.Zero) return;
        DateTime nowUtc = DateTime.UtcNow;
        var key = userId.ToString("N");
        var list = PruneAndGetDismissalsLocked(userId, nowUtc);
        if (list == null)
        {
            list = new List<DismissalEntry>();
            _dismissals[key] = list;
        }

        BaseItemDto? detached = DetachIdentity(identity);
        list.RemoveAll(existing => MatchesDismissal(existing, itemId, detached) ||
            relatedIds.Any(id => existing.ItemId == id || existing.RelatedIds.Contains(id)));
        while (list.Count >= MaxDismissalsPerUser)
        {
            list.RemoveAt(0);
        }

        list.Add(new DismissalEntry
        {
            ItemId = itemId,
            RelatedIds = relatedIds,
            Identity = detached,
            ExpiresAtUtc = nowUtc + DismissalSuppressionWindow
        });
    }

    private static bool MatchesDismissal(DismissalEntry entry, Guid itemId, BaseItemDto? identity)
    {
        if (itemId != Guid.Empty && (entry.ItemId == itemId || entry.RelatedIds.Contains(itemId)))
        {
            return true;
        }

        if (identity != null)
        {
            if (identity.Id != Guid.Empty && (entry.ItemId == identity.Id || entry.RelatedIds.Contains(identity.Id)))
            {
                return true;
            }

            if (entry.Identity != null && SameTitle(entry.Identity, identity))
            {
                return true;
            }
        }

        return false;
    }

    private static BaseItemDto? DetachIdentity(BaseItemDto? item)
    {
        if (item == null) return null;
        return new BaseItemDto
        {
            Id = item.Id,
            Type = item.Type,
            SeriesId = item.SeriesId,
            ParentIndexNumber = item.ParentIndexNumber,
            IndexNumber = item.IndexNumber,
            ProviderIds = item.ProviderIds == null
                ? null
                : new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static UserItemDataDto UserData(Guid itemId, Entry entry) => new()
    {
        Key = itemId.ToString("N"), PlaybackPositionTicks = entry.PositionTicks,
        Played = false, PlayCount = 0, IsFavorite = false, LastPlayedDate = entry.LastPlayedDate
    };

    private static BaseItemDto ForUser(BaseItemDto item, UserItemDataDto userData)
    {
        // Snapshots outlive the catalog cache. Detach nested provider dictionaries/arrays as well
        // as UserData so callers cannot mutate either another response or the persisted snapshot,
        // and strip MediaSources/Path so direct or token-bearing stream URLs are never written to disk.
        var copy = WithUserData(item, userData);
        if (item.ProviderIds != null)
        {
            copy.ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase);
        }

        if (item.Genres != null)
        {
            copy.Genres = item.Genres.ToArray();
        }

        if (item.Tags != null)
        {
            copy.Tags = item.Tags.ToArray();
        }

        return copy;
    }

    private static BaseItemDto WithUserData(BaseItemDto item, UserItemDataDto userData)
    {
        var copy = VirtualItemProjection.ForUser(item, userData);
        copy.MediaSources = null;
        copy.Path = null;
        return copy;
    }

    private Dictionary<string, Dictionary<string, Entry>> Load()
    {
        try
        {
            if (File.Exists(StoragePath))
                return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Entry>>>(File.ReadAllText(StoragePath)) ?? new();
            // Import the previous two-file format once. An empty canonical document prevents resurrection.
            var positionsPath = Path.Combine(_directory, "virtual-resume.json");
            var snapshotsPath = Path.Combine(_directory, "virtual-resume-items.json");
            var positions = File.Exists(positionsPath)
                ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, long>>>(File.ReadAllText(positionsPath)) : null;
            var snapshots = File.Exists(snapshotsPath)
                ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, VirtualResumeItem>>>(File.ReadAllText(snapshotsPath)) : null;
            var result = new Dictionary<string, Dictionary<string, Entry>>(StringComparer.OrdinalIgnoreCase);
            foreach (var user in positions ?? [])
            {
                var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in user.Value.Where(item => item.Value > 0))
                {
                    VirtualResumeItem? snapshot = null;
                    if (snapshots?.TryGetValue(user.Key, out var saved) == true) saved.TryGetValue(item.Key, out snapshot);
                    entries[item.Key] = new Entry { Item = snapshot?.Item, PositionTicks = item.Value, LastPlayedDate = snapshot?.LastPlayedDate ?? DateTime.MinValue };
                }
                result[user.Key] = entries;
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("[Mediarow] Could not load virtual resume state ({ErrorType})", ex.GetType().Name);
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private PendingSnapshot? PreparePersistenceLocked(bool flushImmediately)
    {
        var version = ++_stateVersion;
        if (flushImmediately)
        {
            return new PendingSnapshot(version, JsonSerializer.SerializeToUtf8Bytes(_state));
        }

        if (!_flushScheduled)
        {
            _flushScheduled = true;
            _ = Task.Run(FlushDebouncedAsync);
        }

        return null;
    }

    private async Task FlushDebouncedAsync()
    {
        try
        {
            if (FlushDebounceDelay > TimeSpan.Zero)
            {
                await Task.Delay(FlushDebounceDelay).ConfigureAwait(false);
            }

            PendingSnapshot? pending = null;
            lock (_lock)
            {
                _flushScheduled = false;
                if (_stateVersion > Volatile.Read(ref _flushedVersion))
                {
                    pending = new PendingSnapshot(_stateVersion, JsonSerializer.SerializeToUtf8Bytes(_state));
                }
            }

            if (pending is { } snapshot)
            {
                WriteSnapshot(snapshot.Version, snapshot.Payload);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("[Mediarow] Could not flush virtual resume state ({ErrorType})", ex.GetType().Name);
        }
    }

    private void WriteSnapshot(long version, byte[] payload)
    {
        lock (_ioLock)
        {
            if (version <= _flushedVersion)
            {
                return;
            }

            var temporary = StoragePath + ".tmp";
            try
            {
                Directory.CreateDirectory(_directory);
                using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    file.Write(payload, 0, payload.Length);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, StoragePath, overwrite: true);
                Volatile.Write(ref _flushedVersion, version);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("[Mediarow] Could not save virtual resume state ({ErrorType})", ex.GetType().Name);
            }
        }
    }
}
