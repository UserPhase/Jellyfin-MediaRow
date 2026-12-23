using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.MediaSegments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Persists online skip markers into Jellyfin's MediaSegments table under Mediarow's provider id.
/// Prefers direct transactional writes via <see cref="IDbContextFactory{JellyfinDbContext}"/> scoped strictly
/// to <see cref="ProviderId"/> (mirroring Intro Skipper's JellyfinSegmentStore), with a clean fallback to
/// <see cref="IMediaSegmentManager"/> when no EF context factory is registered (e.g. unit tests).
/// Segment types another provider (e.g. Intro Skipper) already supplies are never overwritten.
/// </summary>
public sealed class MediarowSegmentStore(
    ILibraryManager libraryManager,
    ILogger<MediarowSegmentStore> logger,
    IMediaSegmentManager? mediaSegmentManager = null,
    IDbContextFactory<JellyfinDbContext>? dbContextFactory = null)
{
    /// <summary>Name of Mediarow's <see cref="IMediaSegmentProvider"/>.</summary>
    public const string ProviderName = "Mediarow";

    private const int LockStripes = 32;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Gets the provider id Jellyfin derives for <see cref="ProviderName"/> (MD5 of the lower-cased name, the same
    /// derivation MediaSegmentManager uses), so persisted rows are attributed to the registered provider.
    /// </summary>
    public static string ProviderId { get; } = ProviderName.ToLowerInvariant().GetMD5().ToString("N", CultureInfo.InvariantCulture);

    public bool IsAvailable => dbContextFactory != null || mediaSegmentManager != null;

    /// <summary>Deterministic id for Mediarow's segment of a type on an item.</summary>
    public static Guid SegmentId(Guid itemId, MediaSegmentType type) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes($"mediarow-segment:{itemId:N}:{type}")));

    /// <summary>Whether a segment row was written by Mediarow (fallback check when SegmentProviderId is unavailable).</summary>
    public static bool IsOwnSegment(MediaSegmentDto segment) => segment.Id == SegmentId(segment.ItemId, segment.Type);

    public static MediaSegmentDto ToDto(Guid itemId, SkipSegment segment) => new()
    {
        Id = SegmentId(itemId, segment.Type),
        ItemId = itemId,
        Type = segment.Type,
        StartTicks = segment.StartTicks,
        EndTicks = segment.EndTicks
    };

    /// <summary>
    /// Converts a segment for durable storage in Jellyfin's MediaSegments table, clamping EndTicks to the item's
    /// known RunTimeTicks so stored markers never extend past EOF in native clients or segment editors.
    /// </summary>
    public static MediaSegmentDto ToStoredDto(BaseItem item, SkipSegment segment)
    {
        long endTicks = segment.EndTicks;
        if (item.RunTimeTicks is { } runtime && runtime > 0 && endTicks > runtime && runtime > segment.StartTicks)
        {
            endTicks = runtime;
        }

        return new MediaSegmentDto
        {
            Id = SegmentId(item.Id, segment.Type),
            ItemId = item.Id,
            Type = segment.Type,
            StartTicks = segment.StartTicks,
            EndTicks = endTicks
        };
    }

    /// <summary>The segment types whose presence means the item needs no online lookup.</summary>
    public static bool HasCoreSegments(BaseItem item, IEnumerable<MediaSegmentDto> segments)
    {
        var types = segments.Select(segment => segment.Type).ToHashSet();
        return item is Movie
            ? types.Contains(MediaSegmentType.Outro)
            : types.Contains(MediaSegmentType.Intro) && types.Contains(MediaSegmentType.Outro);
    }

    /// <summary>Whether any stored own segment exceeds the item's now-known runtime and should be re-clamped.</summary>
    public static bool NeedsRuntimeReclamp(BaseItem item, IEnumerable<MediaSegmentDto> ownSegments) =>
        item.RunTimeTicks is { } runtime && runtime > 0 &&
        ownSegments.Any(segment => segment.EndTicks > runtime && runtime > segment.StartTicks);

    /// <summary>Whether the item is a persisted library episode/movie whose library has not disabled Mediarow.</summary>
    public bool CanPersist(BaseItem? item)
    {
        if (!IsAvailable || item is not (Episode or Movie) || item.Id == Guid.Empty)
        {
            return false;
        }

        try
        {
            if (libraryManager.GetItemById(item.Id) == null)
            {
                return false;
            }

            return !IsDisabledIn(libraryManager.GetLibraryOptions(item));
        }
        catch (Exception ex)
        {
            logger.LogDebug("[Mediarow] Could not check segment persistence for {ItemId} ({ErrorType})", item.Id, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Reads all stored segments for <paramref name="item"/> partitioned into Mediarow's own rows
    /// (matched by <see cref="ProviderId"/> when using <see cref="JellyfinDbContext"/>) and foreign rows.
    /// </summary>
    public async Task<(IReadOnlyList<MediaSegmentDto> Own, IReadOnlyList<MediaSegmentDto> Foreign)> GetPartitionedStoredAsync(
        BaseItem item, CancellationToken cancellationToken = default)
    {
        if (dbContextFactory != null)
        {
            try
            {
                await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                var rows = await db.MediaSegments
                    .Where(segment => segment.ItemId == item.Id)
                    .AsNoTracking()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var own = new List<MediaSegmentDto>();
                var foreign = new List<MediaSegmentDto>();
                foreach (var row in rows)
                {
                    var dto = Map(row);
                    if (string.Equals(row.SegmentProviderId, ProviderId, StringComparison.OrdinalIgnoreCase))
                    {
                        own.Add(dto);
                    }
                    else
                    {
                        foreign.Add(dto);
                    }
                }

                return (own, foreign);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug("[Mediarow] Could not read JellyfinDbContext media segments for {ItemId} ({ErrorType})", item.Id, ex.GetType().Name);
                return ([], []);
            }
        }

        var stored = await GetStoredAsync(item).ConfigureAwait(false);
        return (stored.Where(IsOwnSegment).ToList(), stored.Where(segment => !IsOwnSegment(segment)).ToList());
    }

    /// <summary>All stored segments of the item (every provider), or an empty list.</summary>
    public async Task<IReadOnlyList<MediaSegmentDto>> GetStoredAsync(BaseItem item)
    {
        if (dbContextFactory != null)
        {
            var (own, foreign) = await GetPartitionedStoredAsync(item).ConfigureAwait(false);
            return own.Count == 0 ? foreign : foreign.Count == 0 ? own : own.Concat(foreign).ToList();
        }

        if (mediaSegmentManager == null)
        {
            return [];
        }

        try
        {
            if (!mediaSegmentManager.HasSegments(item.Id))
            {
                return [];
            }

            var options = libraryManager.GetLibraryOptions(item) ?? new LibraryOptions();
            var stored = await mediaSegmentManager.GetSegmentsAsync(item, null, options, false).ConfigureAwait(false);
            return stored?.ToList() ?? [];
        }
        catch (Exception ex)
        {
            logger.LogDebug("[Mediarow] Could not read stored media segments for {ItemId} ({ErrorType})", item.Id, ex.GetType().Name);
            return [];
        }
    }

    /// <summary>
    /// Converges Mediarow's rows for the item on <paramref name="segments"/>, skipping types another provider covers.
    /// An empty result never deletes rows (a lookup miss must not erase markers found earlier).
    /// </summary>
    /// <returns>True when rows were written.</returns>
    public async Task<bool> PersistAsync(BaseItem item, IReadOnlyList<SkipSegment> segments, CancellationToken cancellationToken)
    {
        if (segments.Count == 0 || !CanPersist(item))
        {
            return false;
        }

        var gate = _locks[(item.Id.GetHashCode() & int.MaxValue) % LockStripes];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (dbContextFactory != null)
            {
                return await PersistDirectAsync(item, segments, cancellationToken).ConfigureAwait(false);
            }

            var stored = await GetStoredAsync(item).ConfigureAwait(false);
            var own = stored.Where(IsOwnSegment).ToList();
            var foreignTypes = stored.Where(segment => !IsOwnSegment(segment)).Select(segment => segment.Type).ToHashSet();
            var desired = BuildDesired(item, segments, foreignTypes);

            if (Matches(own, desired))
            {
                return false;
            }

            foreach (var row in own)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await mediaSegmentManager!.DeleteSegmentAsync(row.Id).ConfigureAwait(false);
            }

            foreach (var row in desired)
            {
                await mediaSegmentManager!.CreateSegmentAsync(row, ProviderId).ConfigureAwait(false);
            }

            logger.LogDebug("[Mediarow] Persisted {Count} online skip segment(s) for {ItemId}", desired.Count, item.Id);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("[Mediarow] Could not persist online skip segments for {ItemId} ({ErrorType})", item.Id, ex.GetType().Name);
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> PersistDirectAsync(BaseItem item, IReadOnlyList<SkipSegment> segments, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory!.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var existingRows = await db.MediaSegments
            .Where(segment => segment.ItemId == item.Id)
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var own = existingRows
            .Where(segment => string.Equals(segment.SegmentProviderId, ProviderId, StringComparison.OrdinalIgnoreCase))
            .Select(Map)
            .ToList();
        var foreignTypes = existingRows
            .Where(segment => !string.Equals(segment.SegmentProviderId, ProviderId, StringComparison.OrdinalIgnoreCase))
            .Select(segment => segment.Type)
            .ToHashSet();
        var desired = BuildDesired(item, segments, foreignTypes);

        if (Matches(own, desired))
        {
            return false;
        }

        if (desired.Count == 0)
        {
            await db.MediaSegments
                .Where(segment => segment.ItemId == item.Id && segment.SegmentProviderId == ProviderId)
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
            logger.LogDebug("[Mediarow] Removed shadowed Mediarow skip segment(s) for {ItemId} now covered by another provider", item.Id);
            return true;
        }

        var entities = desired.Select(segment => new MediaSegment
        {
            Id = segment.Id,
            ItemId = item.Id,
            StartTicks = segment.StartTicks,
            EndTicks = segment.EndTicks,
            Type = segment.Type,
            SegmentProviderId = ProviderId
        }).ToList();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await db.MediaSegments
                .Where(segment => segment.ItemId == item.Id && segment.SegmentProviderId == ProviderId)
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
            db.MediaSegments.AddRange(entities);
            var written = await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            if (written != entities.Count)
            {
                throw new InvalidOperationException($"Expected to write {entities.Count} media segment(s) but SaveChanges reported {written}.");
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Explicit rollback releases Jellyfin's pessimistic SQLite write lock before disposal.
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception rollbackEx)
            {
                logger.LogDebug("[Mediarow] Failed rolling back media segment transaction for {ItemId} ({ErrorType})", item.Id, rollbackEx.GetType().Name);
            }

            throw;
        }

        logger.LogDebug("[Mediarow] Persisted {Count} online skip segment(s) directly to Jellyfin DB for {ItemId}", entities.Count, item.Id);
        return true;
    }

    private static List<MediaSegmentDto> BuildDesired(
        BaseItem item, IReadOnlyList<SkipSegment> segments, HashSet<MediaSegmentType> foreignTypes) =>
        segments
            .Where(segment => !foreignTypes.Contains(segment.Type))
            .GroupBy(segment => segment.Type)
            .Select(group => ToStoredDto(item, group.First()))
            .Where(dto => dto.EndTicks > dto.StartTicks)
            .ToList();

    private static MediaSegmentDto Map(MediaSegment entity) => new()
    {
        Id = entity.Id,
        ItemId = entity.ItemId,
        StartTicks = entity.StartTicks,
        EndTicks = entity.EndTicks,
        Type = entity.Type
    };

    private static bool Matches(IReadOnlyList<MediaSegmentDto> current, IReadOnlyList<MediaSegmentDto> desired)
    {
        if (current.Count != desired.Count)
        {
            return false;
        }

        var keys = current.Select(segment => (segment.Id, segment.Type, segment.StartTicks, segment.EndTicks)).ToHashSet();
        return desired.All(segment => keys.Contains((segment.Id, segment.Type, segment.StartTicks, segment.EndTicks)));
    }

    internal static bool IsDisabledIn(LibraryOptions? options) =>
        options?.DisabledMediaSegmentProviders is { Length: > 0 } disabled &&
        disabled.Any(entry => string.Equals(entry, ProviderName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(entry, ProviderId, StringComparison.OrdinalIgnoreCase));
}
