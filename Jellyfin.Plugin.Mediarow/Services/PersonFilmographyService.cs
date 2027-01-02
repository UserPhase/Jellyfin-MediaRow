using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Providers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using ImageType = MediaBrowser.Model.Entities.ImageType;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// On-demand enrichment for virtual <see cref="BaseItemKind.Person"/> items and signal-curated TMDB
/// combined-credits filmographies. Never writes .strm files to disk and never runs during movie/series
/// GetItem or PlaybackInfo.
/// Note: TMDB <c>combined_credits</c> returns movie and TV show-level credits (not guaranteed per-episode/season accuracy).
/// </summary>
public sealed class PersonFilmographyService
{
    private const string MediarowProviderId = "Mediarow";
    private const string DefaultImageBaseUrl = "https://image.tmdb.org/t/p/";
    private const int TalkGenreId = 10767;
    private const int NewsGenreId = 10763;
    private const int DocumentaryGenreId = 99;
    private const int MaxBackgroundEnrichmentsPerCall = 3;
    private const string BackgroundEnrichCachePrefix = "mediarow:filmography-provider-enrich:";

    private static readonly TimeSpan BackgroundEnrichHitTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan BackgroundEnrichFailureTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan BackgroundEnrichTimeout = TimeSpan.FromSeconds(6);

    private static readonly Regex SelfOrNoiseRoleRegex = new(
        @"(^|\b)(self|himself|herself|themselves|archive\s+footage|uncredited|guest\s+host|special\s+guest|musical\s+guest|panelist|contestant|interviewee|presenter|host)(\b|$)|\(archive\b|\(uncredited\b|\(short\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> PrimaryCrewJobs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Director",
        "Co-Director",
        "Series Director",
        "Writer",
        "Screenplay",
        "Story",
        "Teleplay",
        "Creator",
        "Showrunner",
        "Producer",
        "Executive Producer",
        "Director of Photography",
        "Original Music Composer",
        "Composer",
        "Editor"
    };

    private static readonly HashSet<string> NoiseCrewJobs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Thanks",
        "Special Thanks",
        "In Memory Of",
        "Archive Footage"
    };

    // Standard TMDB movie & TV genre IDs so filmography cards support genre filters without extra HTTP requests.
    private static readonly IReadOnlyDictionary<int, string> TmdbGenreNames = new Dictionary<int, string>
    {
        [12] = "Adventure",
        [14] = "Fantasy",
        [16] = "Animation",
        [18] = "Drama",
        [27] = "Horror",
        [28] = "Action",
        [35] = "Comedy",
        [36] = "History",
        [37] = "Western",
        [53] = "Thriller",
        [80] = "Crime",
        [99] = "Documentary",
        [878] = "Science Fiction",
        [9648] = "Mystery",
        [10402] = "Music",
        [10749] = "Romance",
        [10751] = "Family",
        [10752] = "War",
        [10759] = "Action & Adventure",
        [10762] = "Kids",
        [10763] = "News",
        [10764] = "Reality",
        [10765] = "Sci-Fi & Fantasy",
        [10766] = "Soap",
        [10767] = "Talk",
        [10768] = "War & Politics",
        [10770] = "TV Movie"
    };

    private readonly ITmdbClient _tmdbClient;
    private readonly DynamicItemCache _itemCache;
    private readonly IServerApplicationHost? _serverApplicationHost;
    private readonly ILogger<PersonFilmographyService> _logger;
    private readonly StremioCatalogProvider? _stremioCatalogProvider;
    private readonly IMemoryCache? _memoryCache;
    private readonly SemaphoreSlim _backgroundEnrichGate = new(2, 2);

    /// <summary>Clock hook for deterministic ordering tests.</summary>
    internal Func<DateTime> UtcNowProvider { get; init; } = static () => DateTime.UtcNow;

    /// <summary>True when TMDB is configured and virtual filmographies can be queried.</summary>
    public bool IsConfigured => _tmdbClient.IsConfigured;

    /// <summary>
    /// Ensures Jellyfin clients (such as Jellyfin Web's <c>itemsByName.js</c>, which gates the Movies and Shows
    /// shelves on truthy <c>MovieCount</c>/<c>SeriesCount</c>) query both filmography shelves whenever TMDB
    /// filmographies are active and the user is permitted to browse them. Clients hide shelves that return empty.
    /// Adds zero extra HTTP requests to <c>GetItem</c>.
    /// </summary>
    public void EnsureFilmographySectionCounts(BaseItemDto personDto, ParentalRuleSet rules)
    {
        if (!IsConfigured || personDto.Type != BaseItemKind.Person)
        {
            return;
        }

        if (rules.CanBrowseVirtualMovies && personDto.MovieCount is null or <= 0)
        {
            personDto.MovieCount = 1;
        }

        if ((rules.CanBrowseVirtualSeries || rules.CanBrowseVirtualAnime) && personDto.SeriesCount is null or <= 0)
        {
            personDto.SeriesCount = 1;
        }
    }

    public PersonFilmographyService(
        ITmdbClient tmdbClient,
        DynamicItemCache itemCache,
        IServerApplicationHost? serverApplicationHost,
        ILogger<PersonFilmographyService> logger,
        StremioCatalogProvider? stremioCatalogProvider = null,
        IMemoryCache? memoryCache = null)
    {
        _tmdbClient = tmdbClient;
        _itemCache = itemCache;
        _serverApplicationHost = serverApplicationHost;
        _logger = logger;
        _stremioCatalogProvider = stremioCatalogProvider;
        _memoryCache = memoryCache;
    }

    /// <summary>
    /// Enriches a cached virtual <see cref="BaseItemKind.Person"/> DTO on demand with TMDB biography,
    /// birthday, birthplace, and headshot URL.
    /// </summary>
    public async Task<BaseItemDto> EnrichPersonDtoAsync(BaseItemDto personStub, CancellationToken cancellationToken = default)
    {
        if (personStub.Type != BaseItemKind.Person || !_tmdbClient.IsConfigured)
        {
            return personStub;
        }

        // Skip re-fetching if this virtual person already carries enriched biographical fields.
        if (!string.IsNullOrWhiteSpace(personStub.Overview) ||
            personStub.PremiereDate.HasValue ||
            personStub.ProductionLocations is { Length: > 0 })
        {
            return personStub;
        }

        int? tmdbPersonId = await ResolveTmdbPersonIdAsync(personStub.ProviderIds, personStub.Name, cancellationToken)
            .ConfigureAwait(false);
        if (!tmdbPersonId.HasValue)
        {
            return personStub;
        }

        var detailsTask = _tmdbClient.GetPersonDetailsAsync(tmdbPersonId.Value, cancellationToken);
        var imageBaseUrlTask = GetImageBaseUrlSafeAsync(cancellationToken);
        await Task.WhenAll(detailsTask, imageBaseUrlTask).ConfigureAwait(false);

        var details = await detailsTask.ConfigureAwait(false);
        if (details == null)
        {
            return personStub;
        }

        var imageBaseUrl = await imageBaseUrlTask.ConfigureAwait(false);
        var enriched = VirtualItemProjection.WithoutUserData(personStub);
        enriched.ServerId ??= _serverApplicationHost?.SystemId;
        if (!string.IsNullOrWhiteSpace(details.Name))
        {
            enriched.Name = details.Name;
        }

        if (!string.IsNullOrWhiteSpace(details.Biography))
        {
            enriched.Overview = details.Biography;
        }

        if (!string.IsNullOrWhiteSpace(details.Birthday) &&
            DateTime.TryParse(details.Birthday, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var birthday))
        {
            enriched.PremiereDate = birthday;
            enriched.ProductionYear = birthday.Year;
        }

        if (!string.IsNullOrWhiteSpace(details.Deathday) &&
            DateTime.TryParse(details.Deathday, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var deathday))
        {
            enriched.EndDate = deathday;
        }

        if (!string.IsNullOrWhiteSpace(details.PlaceOfBirth))
        {
            enriched.ProductionLocations = [details.PlaceOfBirth];
        }

        var providerIds = enriched.ProviderIds != null
            ? new Dictionary<string, string>(enriched.ProviderIds, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        providerIds["Tmdb"] = tmdbPersonId.Value.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(details.ImdbId))
        {
            providerIds["Imdb"] = details.ImdbId.Trim();
        }
        enriched.ProviderIds = providerIds;

        string? headshotUrl = !string.IsNullOrWhiteSpace(details.ProfilePath)
            ? $"{imageBaseUrl}w300{details.ProfilePath}"
            : _itemCache.GetImageUrl(enriched.Id);

        if (!string.IsNullOrWhiteSpace(headshotUrl) && OutboundHttpSecurity.TryValidateUri(headshotUrl, out var validHeadshot))
        {
            headshotUrl = validHeadshot.AbsoluteUri;
            enriched.ImageTags = enriched.ImageTags != null
                ? new Dictionary<ImageType, string>(enriched.ImageTags)
                : new Dictionary<ImageType, string>();
            enriched.ImageTags[ImageType.Primary] = "dynamic";
            enriched.PrimaryImageAspectRatio = 0.667;
        }
        else
        {
            headshotUrl = null;
        }

        _itemCache.StoreItem(enriched, headshotUrl);
        return enriched;
    }

    private sealed class MergedCredit
    {
        public MergedCredit(BaseItemKind kind, int tmdbId, TmdbPersonCredit best)
        {
            Kind = kind;
            TmdbId = tmdbId;
            Best = best;
        }

        public BaseItemKind Kind { get; }
        public int TmdbId { get; }
        public TmdbPersonCredit Best { get; set; }
        public bool HasStrongCastRole { get; set; }
        public bool HasPrimaryCrewRole { get; set; }
        public bool HasAnyCastRole { get; set; }
        public bool HasNonNoiseCrewRole { get; set; }
        public int? MaxEpisodeCount { get; set; }
        public bool IsTalkOrNews { get; set; }
        public bool IsDocumentary { get; set; }
        public bool IsVideoCompilation { get; set; }
        public bool LooksLikeShort { get; set; }
    }

    /// <summary>
    /// Resolves a person (virtual or native) to their TMDB combined movie + TV show credits and returns
    /// signal-curated, deduplicated virtual <see cref="BaseItemDto"/> entries cached in <see cref="DynamicItemCache"/>.
    /// No .strm files are created on disk and zero per-item HTTP calls run on the request path.
    /// </summary>
    public async Task<List<BaseItemDto>> GetVirtualFilmographyAsync(
        BaseItem? nativePerson,
        BaseItemDto? virtualPerson,
        IReadOnlySet<BaseItemKind> requestedTypes,
        bool? includeAllCreditsOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!_tmdbClient.IsConfigured || requestedTypes.Count == 0)
        {
            return new List<BaseItemDto>();
        }

        var providerIds = virtualPerson?.ProviderIds ?? nativePerson?.ProviderIds;
        var personName = virtualPerson?.Name ?? nativePerson?.Name;

        int? tmdbPersonId = await ResolveTmdbPersonIdAsync(providerIds, personName, cancellationToken)
            .ConfigureAwait(false);
        if (!tmdbPersonId.HasValue)
        {
            return new List<BaseItemDto>();
        }

        var creditsTask = _tmdbClient.GetPersonCombinedCreditsAsync(tmdbPersonId.Value, cancellationToken);
        var imageBaseUrlTask = GetImageBaseUrlSafeAsync(cancellationToken);
        await Task.WhenAll(creditsTask, imageBaseUrlTask).ConfigureAwait(false);

        var credits = await creditsTask.ConfigureAwait(false);
        if (credits == null)
        {
            return new List<BaseItemDto>();
        }

        var imageBaseUrl = await imageBaseUrlTask.ConfigureAwait(false);
        var merged = new Dictionary<(BaseItemKind Kind, int TmdbId), MergedCredit>();

        AccumulateCredits(merged, credits.Cast, isCast: true, requestedTypes);
        AccumulateCredits(merged, credits.Crew, isCast: false, requestedTypes);

        var config = MediarowPlugin.Instance?.Configuration;
        bool includeAllCredits = includeAllCreditsOverride ?? (config?.IncludeAllFilmographyCredits == true);
        var todayUtc = UtcNowProvider().Date;

        var selected = includeAllCredits
            ? merged.Values.ToList()
            : merged.Values.Where(entry => IsHighSignalCredit(entry, todayUtc)).ToList();

        // Non-destructive fallback: if signal filtering removed every credit (e.g. a short-film director or
        // talk-show host), keep all deduplicated credits rather than showing an empty page.
        if (selected.Count == 0 && merged.Count > 0)
        {
            selected = merged.Values.ToList();
        }

        var results = new List<BaseItemDto>(selected.Count);
        foreach (var entry in selected)
        {
            var dto = CreateVirtualCreditDto(entry.Kind, entry.TmdbId, entry.Best, imageBaseUrl, config, todayUtc);
            results.Add(dto);
        }

        results = ApplyDefaultOrder(results, todayUtc).ToList();

        // Off-hot-path bounded enrichment for configured Stremio/Cinemeta provider when artwork/rating is missing.
        QueueBoundedProviderEnrichment(results, config);

        _logger.LogDebug("[Mediarow] Resolved {Count}/{Total} virtual filmography credits for TMDB person {PersonId} (includeAll={IncludeAll})",
            results.Count, merged.Count, tmdbPersonId.Value, includeAllCredits);
        return results;
    }

    /// <summary>
    /// Default reverse-chronological ordering for merged filmography items:
    /// Bucket 0 = released titles (newest year/date first, local/saved preferred on tie, then rating/name);
    /// Bucket 1 = upcoming/unreleased titles (grouped cleanly after released, soonest first);
    /// Bucket 2 = undated/TBA titles (pushed to the end so missing dates never scramble order).
    /// </summary>
    internal static IEnumerable<BaseItemDto> ApplyDefaultOrder(IEnumerable<BaseItemDto> items, DateTime todayUtc)
    {
        return items
            .OrderBy(item => GetOrderBucket(item, todayUtc))
            .ThenByDescending(item => GetOrderBucket(item, todayUtc) == 0 ? GetEffectiveYear(item) : 0)
            .ThenByDescending(item => GetOrderBucket(item, todayUtc) == 0 ? GetEffectiveDate(item) : DateTime.MinValue)
            .ThenBy(item => GetOrderBucket(item, todayUtc) == 1 ? GetEffectiveYear(item) : int.MaxValue)
            .ThenBy(item => GetOrderBucket(item, todayUtc) == 1 ? GetEffectiveDate(item) : DateTime.MaxValue)
            .ThenBy(item => SearchResultFactory.IsDynamicItem(item) ? 1 : 0)
            .ThenByDescending(item => item.CommunityRating ?? 0f)
            .ThenBy(item => item.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase);
    }

    internal static int GetOrderBucket(BaseItemDto item, DateTime todayUtc)
    {
        if (item.PremiereDate is { } premiere)
        {
            return premiere.Date <= todayUtc ? 0 : 1;
        }

        if (item.ProductionYear is { } year and > 0)
        {
            return year <= todayUtc.Year ? 0 : 1;
        }

        return 2;
    }

    private static int GetEffectiveYear(BaseItemDto item) =>
        item.ProductionYear is { } y and > 0
            ? y
            : item.PremiereDate?.Year ?? 0;

    private static DateTime GetEffectiveDate(BaseItemDto item) =>
        item.PremiereDate ?? (item.ProductionYear is { } y and > 0
            ? new DateTime(y, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            : DateTime.MinValue);

    private static void AccumulateCredits(
        Dictionary<(BaseItemKind Kind, int TmdbId), MergedCredit> merged,
        IEnumerable<TmdbPersonCredit>? list,
        bool isCast,
        IReadOnlySet<BaseItemKind> requestedTypes)
    {
        if (list == null)
        {
            return;
        }

        foreach (var credit in list)
        {
            if (credit == null || credit.Id <= 0 || credit.Adult)
            {
                continue;
            }

            BaseItemKind kind;
            if (string.Equals(credit.MediaType, "movie", StringComparison.OrdinalIgnoreCase))
            {
                kind = BaseItemKind.Movie;
            }
            else if (string.Equals(credit.MediaType, "tv", StringComparison.OrdinalIgnoreCase))
            {
                kind = BaseItemKind.Series;
            }
            else
            {
                continue;
            }

            if (!requestedTypes.Contains(kind))
            {
                continue;
            }

            var displayTitle = kind == BaseItemKind.Movie
                ? (!string.IsNullOrWhiteSpace(credit.Title) ? credit.Title : credit.OriginalTitle)
                : (!string.IsNullOrWhiteSpace(credit.Name) ? credit.Name : credit.OriginalName);
            if (string.IsNullOrWhiteSpace(displayTitle))
            {
                continue;
            }

            var key = (kind, credit.Id);
            if (!merged.TryGetValue(key, out var entry))
            {
                entry = new MergedCredit(kind, credit.Id, credit);
                merged[key] = entry;
            }
            else if (credit.Popularity > entry.Best.Popularity ||
                     (string.IsNullOrEmpty(entry.Best.PosterPath) && !string.IsNullOrEmpty(credit.PosterPath)))
            {
                entry.Best = credit;
            }

            if (credit.Video)
            {
                entry.IsVideoCompilation = true;
            }

            if (credit.GenreIds != null)
            {
                if (credit.GenreIds.Contains(TalkGenreId) || credit.GenreIds.Contains(NewsGenreId))
                {
                    entry.IsTalkOrNews = true;
                }

                if (credit.GenreIds.Contains(DocumentaryGenreId))
                {
                    entry.IsDocumentary = true;
                }
            }

            if (displayTitle.Contains("(short)", StringComparison.OrdinalIgnoreCase) ||
                credit.Character?.Contains("(short)", StringComparison.OrdinalIgnoreCase) == true)
            {
                entry.LooksLikeShort = true;
            }

            if (credit.EpisodeCount is > 0 && (!entry.MaxEpisodeCount.HasValue || credit.EpisodeCount.Value > entry.MaxEpisodeCount.Value))
            {
                entry.MaxEpisodeCount = credit.EpisodeCount.Value;
            }

            if (isCast)
            {
                entry.HasAnyCastRole = true;
                if (!IsSelfOrNoiseRole(credit.Character))
                {
                    entry.HasStrongCastRole = true;
                }
            }
            else
            {
                var job = credit.Job?.Trim();
                if (!string.IsNullOrEmpty(job))
                {
                    if (PrimaryCrewJobs.Contains(job))
                    {
                        entry.HasPrimaryCrewRole = true;
                        entry.HasNonNoiseCrewRole = true;
                    }
                    else if (!NoiseCrewJobs.Contains(job))
                    {
                        entry.HasNonNoiseCrewRole = true;
                    }
                }
            }
        }
    }

    private static bool IsSelfOrNoiseRole(string? character)
    {
        if (string.IsNullOrWhiteSpace(character))
        {
            return false;
        }

        return SelfOrNoiseRoleRegex.IsMatch(character.Trim());
    }

    private static bool IsHighSignalCredit(MergedCredit entry, DateTime todayUtc)
    {
        if (entry.IsVideoCompilation || entry.LooksLikeShort)
        {
            return false;
        }

        // Talk shows and news programs are low-signal clutter unless the person holds a primary creative role.
        if (entry.IsTalkOrNews && !entry.HasPrimaryCrewRole)
        {
            return false;
        }

        // Require at least one meaningful acting or creative crew credit (drops Self/Archive/Uncredited/Thanks noise).
        bool hasMeaningfulRole = entry.HasStrongCastRole || entry.HasPrimaryCrewRole || (!entry.HasAnyCastRole && entry.HasNonNoiseCrewRole);
        if (!hasMeaningfulRole)
        {
            return false;
        }

        // Documentary appearances where the person is only cast (not director/writer/producer) and unbilled/low-vote.
        if (entry.IsDocumentary && !entry.HasPrimaryCrewRole && entry.Best.VoteCount < 20)
        {
            return false;
        }

        // Filter single-episode TV guest cameos unless the person is a director/writer/creator/producer of the series.
        if (entry.Kind == BaseItemKind.Series &&
            !entry.HasPrimaryCrewRole &&
            entry.MaxEpisodeCount is 1)
        {
            return false;
        }

        // Drop obvious shorts/unreleased-ghost/posterless filler with virtually no audience signal.
        var releaseDate = ParseDate(entry.Kind == BaseItemKind.Movie ? entry.Best.ReleaseDate : entry.Best.FirstAirDate);
        bool isUpcoming = releaseDate.HasValue && releaseDate.Value.Date > todayUtc;
        if (!isUpcoming &&
            string.IsNullOrWhiteSpace(entry.Best.PosterPath) &&
            entry.Best.VoteCount < 10 &&
            entry.Best.Popularity < 2.0)
        {
            return false;
        }

        return true;
    }

    private BaseItemDto CreateVirtualCreditDto(
        BaseItemKind kind,
        int tmdbId,
        TmdbPersonCredit credit,
        string imageBaseUrl,
        PluginConfiguration? config,
        DateTime todayUtc)
    {
        var isMovie = kind == BaseItemKind.Movie;
        var title = (isMovie
            ? (!string.IsNullOrWhiteSpace(credit.Title) ? credit.Title : credit.OriginalTitle)
            : (!string.IsNullOrWhiteSpace(credit.Name) ? credit.Name : credit.OriginalName))!.Trim();
        var originalTitle = isMovie ? credit.OriginalTitle : credit.OriginalName;
        var dateString = isMovie ? credit.ReleaseDate : credit.FirstAirDate;
        var premiereDate = ParseDate(dateString);

        var isReleased = !premiereDate.HasValue || premiereDate.Value.Date <= todayUtc;
        var requiresPersistence = config?.StreamProvider == StreamProvider.AIOStreams && config.EnablePersistence != true;
        var shouldBePlayable = !requiresPersistence && (config?.ShowUnreleasedStreams == true || isReleased);

        Guid itemId;
        string providerMarker;
        string userDataKey;
        if (isMovie)
        {
            var dynamicUri = DynamicUri.FromTmdb(tmdbId);
            itemId = dynamicUri.ToGuid();
            providerMarker = dynamicUri.ToProviderIdValue();
            userDataKey = dynamicUri.ToString();
        }
        else
        {
            // Namespace-separated from DynamicUri.FromTmdb(movieId) so TV shows and movies sharing a TMDB ID never collide.
            itemId = SearchResultFactory.GenerateTmdbSeriesGuid(tmdbId);
            providerMarker = $"pending:tmdb:tv:{tmdbId}";
            userDataKey = $"dynamic://tmdb-tv/{tmdbId}";
        }

        var genres = credit.GenreIds?
            .Select(id => TmdbGenreNames.TryGetValue(id, out var name) ? name : null)
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToArray() ?? Array.Empty<string>();

        var dto = new BaseItemDto
        {
            Id = itemId,
            ServerId = _serverApplicationHost?.SystemId,
            Name = title,
            OriginalTitle = originalTitle,
            Overview = credit.Overview,
            Type = kind,
            MediaType = (isMovie && shouldBePlayable) ? Jellyfin.Data.Enums.MediaType.Video : default,
            IsFolder = !isMovie,
            ProductionYear = premiereDate?.Year,
            PremiereDate = premiereDate,
            CommunityRating = credit.VoteAverage > 0 ? (float)credit.VoteAverage : null,
            Genres = genres,
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Tmdb"] = tmdbId.ToString(CultureInfo.InvariantCulture),
                [MediarowProviderId] = providerMarker
            },
            UserData = new UserItemDataDto
            {
                Key = userDataKey,
                PlaybackPositionTicks = 0,
                PlayCount = 0,
                IsFavorite = false,
                Played = false
            }
        };

        if (!shouldBePlayable)
        {
            dto.LocationType = LocationType.Virtual;
        }

        string? posterUrl = null;
        if (!string.IsNullOrWhiteSpace(credit.PosterPath))
        {
            posterUrl = $"{imageBaseUrl}w500{credit.PosterPath}";
            dto.ImageTags = new Dictionary<ImageType, string>
            {
                [ImageType.Primary] = "dynamic"
            };
            dto.PrimaryImageAspectRatio = 0.667;
        }

        string? backdropUrl = null;
        if (!string.IsNullOrWhiteSpace(credit.BackdropPath))
        {
            backdropUrl = $"{imageBaseUrl}w1280{credit.BackdropPath}";
            dto.BackdropImageTags = ["dynamic"];
        }

        // Preserve any already-enriched cached entry (e.g. with IMDb ID/artwork/rating/people from Home, Search,
        // or previous background Cinemeta enrichment) instead of downgrading it.
        var existing = _itemCache.GetItem(itemId);
        if (existing != null &&
            existing.Type == kind &&
            SearchResultFactory.IsDynamicItem(existing) &&
            (existing.ProviderIds?.ContainsKey("Imdb") == true ||
             existing.People is { Length: > 0 } ||
             (posterUrl == null && existing.ImageTags?.ContainsKey(ImageType.Primary) == true)))
        {
            return VirtualItemProjection.WithoutUserData(existing);
        }

        _itemCache.StoreItem(dto, posterUrl, backdropUrl);
        return dto;
    }

    /// <summary>
    /// Bounded, cached, off-hot-path fallback enrichment via a configured Stremio/Cinemeta provider for credits
    /// that already carry an IMDb ID and lack artwork or rating. Never blocks initial filmography rendering.
    /// </summary>
    private void QueueBoundedProviderEnrichment(IReadOnlyList<BaseItemDto> credits, PluginConfiguration? config)
    {
        if (_stremioCatalogProvider == null ||
            _memoryCache == null ||
            config?.CatalogProvider != CatalogProvider.StremioAddon)
        {
            return;
        }

        var targets = new List<(BaseItemDto Item, string ImdbId)>(MaxBackgroundEnrichmentsPerCall);
        foreach (var credit in credits)
        {
            if (targets.Count >= MaxBackgroundEnrichmentsPerCall)
            {
                break;
            }

            if (credit.ProviderIds?.TryGetValue("Imdb", out var imdbId) != true ||
                string.IsNullOrWhiteSpace(imdbId))
            {
                continue;
            }

            bool needsFallback = credit.ImageTags?.ContainsKey(ImageType.Primary) != true ||
                !credit.CommunityRating.HasValue;
            if (!needsFallback)
            {
                continue;
            }

            var cacheKey = $"{BackgroundEnrichCachePrefix}{credit.Type}:{imdbId.Trim().ToLowerInvariant()}";
            if (_memoryCache.TryGetValue(cacheKey, out _))
            {
                continue;
            }

            _memoryCache.Set(cacheKey, true, BackgroundEnrichFailureTtl);
            targets.Add((credit, imdbId.Trim()));
        }

        if (targets.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            foreach (var (credit, imdbId) in targets)
            {
                var cacheKey = $"{BackgroundEnrichCachePrefix}{credit.Type}:{imdbId.ToLowerInvariant()}";
                await _backgroundEnrichGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    using var timeoutCts = new CancellationTokenSource(BackgroundEnrichTimeout);
                    CatalogItemDetails? details = credit.Type == BaseItemKind.Movie
                        ? await _stremioCatalogProvider.GetMovieDetailsAsync(imdbId, timeoutCts.Token).ConfigureAwait(false)
                        : await _stremioCatalogProvider.GetSeriesDetailsAsync(imdbId, timeoutCts.Token).ConfigureAwait(false);

                    if (details == null)
                    {
                        continue;
                    }

                    var current = _itemCache.GetItem(credit.Id);
                    if (current == null || !SearchResultFactory.IsDynamicItem(current))
                    {
                        continue;
                    }

                    var updated = VirtualItemProjection.WithoutUserData(current);
                    string? posterUrl = _itemCache.GetImageUrl(credit.Id);
                    string? backdropUrl = _itemCache.GetBackdropUrl(credit.Id);

                    if (string.IsNullOrWhiteSpace(posterUrl) && !string.IsNullOrWhiteSpace(details.PosterUrl))
                    {
                        posterUrl = details.PosterUrl;
                        updated.ImageTags = updated.ImageTags != null
                            ? new Dictionary<ImageType, string>(updated.ImageTags)
                            : new Dictionary<ImageType, string>();
                        updated.ImageTags[ImageType.Primary] = "dynamic";
                        updated.PrimaryImageAspectRatio ??= 0.667;
                    }

                    if (string.IsNullOrWhiteSpace(backdropUrl) && !string.IsNullOrWhiteSpace(details.BackdropUrl))
                    {
                        backdropUrl = details.BackdropUrl;
                        updated.BackdropImageTags = ["dynamic"];
                    }

                    if (!updated.CommunityRating.HasValue && details.Rating is > 0)
                    {
                        updated.CommunityRating = (float)details.Rating.Value;
                    }

                    _itemCache.StoreItem(updated, posterUrl, backdropUrl);
                    _memoryCache.Set(cacheKey, true, BackgroundEnrichHitTtl);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug("[Mediarow] Background filmography provider enrichment skipped for {ImdbId} ({ErrorType})",
                        imdbId, ex.GetType().Name);
                    _memoryCache.Set(cacheKey, true, BackgroundEnrichFailureTtl);
                }
                finally
                {
                    _backgroundEnrichGate.Release();
                }
            }
        });
    }

    private async Task<int?> ResolveTmdbPersonIdAsync(
        IReadOnlyDictionary<string, string>? providerIds,
        string? personName,
        CancellationToken cancellationToken)
    {
        if (providerIds != null &&
            providerIds.TryGetValue("Tmdb", out var tmdbStr) &&
            int.TryParse(tmdbStr?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed > 0)
        {
            return parsed;
        }

        if (string.IsNullOrWhiteSpace(personName))
        {
            return null;
        }

        var match = await _tmdbClient.SearchPersonByNameAsync(personName, cancellationToken).ConfigureAwait(false);
        return match is { Id: > 0 } ? match.Id : null;
    }

    private async Task<string> GetImageBaseUrlSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var url = await _tmdbClient.GetImageBaseUrlAsync(cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(url) ? DefaultImageBaseUrl : url;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return DefaultImageBaseUrl;
        }
    }

    private static DateTime? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }
}
