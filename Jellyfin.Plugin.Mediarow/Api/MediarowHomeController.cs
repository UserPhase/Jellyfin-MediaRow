using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.HomeScreen;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Mediarow.Api;

/// <summary>
/// Server-owned Home section API for the Mediarow web client.
/// </summary>
[ApiController]
[Authorize]
[Route("Mediarow/Home")]
public sealed class MediarowHomeController : ControllerBase
{
    private readonly HomeSectionManager _manager;
    private readonly UserPreferenceStore _preferenceStore;
    private readonly UserPreferenceFilter _preferences;
    private readonly HomeSectionBootstrapper _bootstrapper;
    private readonly UserPermissionGuard _guard;
    private readonly DynamicItemCache _itemCache;
    private readonly VirtualResumeTracker _resumeTracker;
    private readonly CatalogDiscoveryService _discovery;
    private readonly ILibraryManager? _libraryManager;
    private readonly IUserManager? _userManager;
    private readonly IUserDataManager? _userDataManager;
    private readonly PersistenceService? _persistenceService;

    public MediarowHomeController(
        HomeSectionManager manager,
        UserPreferenceStore preferenceStore,
        UserPreferenceFilter preferences,
        HomeSectionBootstrapper bootstrapper,
        UserPermissionGuard guard,
        DynamicItemCache itemCache,
        VirtualResumeTracker resumeTracker,
        CatalogDiscoveryService discovery,
        ILibraryManager? libraryManager = null,
        IUserManager? userManager = null,
        IUserDataManager? userDataManager = null,
        PersistenceService? persistenceService = null)
    {
        _manager = manager;
        _preferenceStore = preferenceStore;
        _preferences = preferences;
        _bootstrapper = bootstrapper;
        _guard = guard;
        _itemCache = itemCache;
        _resumeTracker = resumeTracker;
        _discovery = discovery;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _persistenceService = persistenceService;
    }

    [AllowAnonymous]
    [HttpGet("mediarow-home.js")]
    public IActionResult GetHomeScript()
    {
        if (Response != null)
        {
            Response.Headers.CacheControl = "no-cache";
        }

        return GetEmbeddedAsset("mediarow-home.js", "application/javascript");
    }

    [AllowAnonymous]
    [HttpGet("mediarow-home.css")]
    public IActionResult GetHomeStyles()
    {
        if (Response != null)
        {
            Response.Headers.CacheControl = "no-cache";
        }

        string css = ReadEmbeddedText("mediarow-home.css") ?? string.Empty;
        if (MediarowPlugin.Instance?.Configuration.NetflixStylePlayerButtons ?? true)
        {
            css += "\n" + ReadEmbeddedText("mediarow-player.css");
        }

        return Content(css, "text/css");
    }

    private static string? ReadEmbeddedText(string assetName)
    {
        using Stream? stream = typeof(MediarowHomeController).Assembly.GetManifestResourceStream($"Jellyfin.Plugin.Mediarow.Web.{assetName}");
        if (stream == null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [HttpGet("Sections")]
    public ActionResult<HomeSectionsResult> GetSections([FromQuery] Guid userId)
    {
        UserAccessResult access = _guard.Resolve(User, userId);
        if (!access.Succeeded)
        {
            return Deny(access.Failure);
        }

        _bootstrapper.RegisterConfiguredSections();
        // Hidden rows are removed and Order is rewritten to the user's position, so clients that sort by Order follow it.
        HomeSectionInfo[] sections = _preferences
            .ArrangeSections(access.Context!.UserId, _manager.GetSections(), section => section.Id)
            .Select((section, index) => new HomeSectionInfo
            {
                Id = section.Id,
                DisplayTitle = section.DisplayTitle,
                Order = index,
                Limit = section.Limit,
                Route = section.Route,
                AdditionalData = section.AdditionalData
            })
            .ToArray();
        PluginConfiguration config = MediarowPlugin.Instance?.Configuration ?? new PluginConfiguration();
        return new HomeSectionsResult(sections)
        {
            HomeRowsEnabled = config.EnableHomeRows,
            ContentCategories = HomeRowContentFilter.GetCategories(config)
        };
    }

    [HttpGet("PlayerSettings")]
    public ActionResult<PlayerSettingsResult> GetPlayerSettings()
    {
        PluginConfiguration config = MediarowPlugin.Instance?.Configuration ?? new PluginConfiguration();
        var introSkipper = IntroSkipperInterop.Detect();
        if (Response != null)
        {
            Response.Headers.CacheControl = "no-store";
        }

        return new PlayerSettingsResult
        {
            SkipButtonHideBeforeEndSeconds = Math.Clamp(config.SkipButtonHideBeforeEndSeconds, 0, 120),
            AutoSkipIntro = config.AutoSkipIntro,
            AutoSkipRecap = config.AutoSkipRecap,
            DeferSkipButtonToIntroSkipper = config.DeferSkipButtonToIntroSkipper,
            IntroSkipperInstalled = introSkipper.Installed,
            IntroSkipperManagesSkipButton = introSkipper.ManagesSkipButton
        };
    }

    public sealed class PlayerSettingsResult
    {
        public int SkipButtonHideBeforeEndSeconds { get; init; }

        public bool AutoSkipIntro { get; init; }

        public bool AutoSkipRecap { get; init; }

        public bool DeferSkipButtonToIntroSkipper { get; init; } = true;

        public bool IntroSkipperInstalled { get; init; }

        public bool IntroSkipperManagesSkipButton { get; init; }
    }

    [HttpGet("Section/{id}")]
    public async Task<ActionResult<QueryResult<BaseItemDto>>> GetSection(
        [FromRoute] string id,
        [FromQuery] Guid userId,
        [FromQuery] string? language = null,
        [FromQuery] string? contentCategory = null,
        CancellationToken cancellationToken = default)
    {
        if (contentCategory != null && contentCategory is not ("Movies" or "Series" or "Anime"))
        {
            return BadRequest(new { Error = "Content category must be Movies, Series, or Anime." });
        }

        UserAccessResult access = _guard.Resolve(User, userId);
        if (!access.Succeeded)
        {
            return Deny(access.Failure);
        }

        UserSessionContext session = access.Context!;
        _bootstrapper.RegisterConfiguredSections();
        IReadOnlyDictionary<string, string> parameters = Request.Query
            .Where(pair => !pair.Key.Equals("userId", StringComparison.OrdinalIgnoreCase) &&
                !pair.Key.Equals("language", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        QueryResult<BaseItemDto> result = await _manager.ExecuteAsync(id, new HomeSectionRequest
        {
            UserId = session.UserId,
            Language = language,
            Parameters = parameters
        }, cancellationToken);

        // Section results are cached; project per request so the cached instances stay untouched.
        IReadOnlyDictionary<Guid, long> resumeTicks = _resumeTracker.GetResumeTicksForUser(session.UserId);
        HomeItemContext itemContext = id.Equals("Mediarow_ContinueWatching", StringComparison.OrdinalIgnoreCase)
            ? HomeItemContext.ContinueWatching : HomeItemContext.DiscoveryRow;
        if (itemContext == HomeItemContext.ContinueWatching && Response != null)
        {
            Response.Headers.CacheControl = "no-store";
        }
        BaseItemDto[] items = _preferences.FilterItems(session.UserId, _guard.FilterVisible(session, result.Items ?? Array.Empty<BaseItemDto>()), itemContext)
            .Select(item => ProjectForUser(item, resumeTicks))
            .ToArray();
        return new QueryResult<BaseItemDto>(items);
    }

    /// <summary>
    /// One page of a Home row's catalog for "See All": offset = pageIndex * pageSize.
    /// <paramref name="catalogId"/> is the row's section id (Popular, a genre row or an admin catalog row).
    /// </summary>
    [HttpGet("Catalog/{catalogId}/Page")]
    public async Task<ActionResult<CatalogPageResult>> GetCatalogPage(
        [FromRoute] string catalogId,
        [FromQuery] Guid userId,
        [FromQuery] int pageIndex = 0,
        [FromQuery] int pageSize = 40,
        [FromQuery] string? contentCategory = null,
        CancellationToken cancellationToken = default)
    {
        if (contentCategory != null && contentCategory is not ("Movies" or "Series" or "Anime"))
        {
            return BadRequest(new { Error = "Content category must be Movies, Series, or Anime." });
        }

        if (pageIndex < 0 || pageSize < 1 || pageSize > CatalogDiscoveryService.MaxPageSize)
        {
            return BadRequest(new { Error = $"pageIndex must be 0 or more and pageSize 1-{CatalogDiscoveryService.MaxPageSize}." });
        }

        UserAccessResult access = _guard.Resolve(User, userId);
        if (!access.Succeeded)
        {
            return Deny(access.Failure);
        }

        _bootstrapper.RegisterConfiguredSections();
        IHomeSection? section = _manager.GetSections()
            .FirstOrDefault(candidate => candidate.Id.Equals(catalogId, StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<CatalogDiscoveryRequest>? requests = section switch
        {
            DiscoveryCatalogHomeSection catalog => _discovery.BuildRequests(catalog.Selection, contentCategory),
            VirtualCatalogHomeSection row => _discovery.BuildRequests(
                row.Id.Equals("Mediarow_Popular", StringComparison.OrdinalIgnoreCase) ? null : row.AdditionalData ?? row.DisplayTitle,
                contentCategory),
            _ => null
        };
        if (section == null)
        {
            return NotFound(new { Error = "Catalog not found." });
        }

        if (requests == null)
        {
            return BadRequest(new { Error = "This row has no catalog to page through." });
        }

        var (pageItems, hasMore) = await _discovery.GetPageAsync(requests, pageIndex, pageSize, contentCategory, cancellationToken);
        UserSessionContext session = access.Context!;
        IReadOnlyDictionary<Guid, long> resumeTicks = _resumeTracker.GetResumeTicksForUser(session.UserId);
        BaseItemDto[] items = _preferences.FilterItems(session.UserId, _guard.FilterVisible(session, pageItems), HomeItemContext.DiscoveryRow)
            .Select(item => ProjectForUser(item, resumeTicks))
            .ToArray();
        return new CatalogPageResult(items, pageIndex, pageSize, hasMore)
        {
            CatalogId = section.Id,
            DisplayTitle = section.DisplayTitle
        };
    }

    /// <summary>
    /// Catalogs and genres an administrator can add to Home.
    /// </summary>
    [HttpGet("Catalogs")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<CatalogOptions>> GetAvailableCatalogs(CancellationToken cancellationToken = default)
    {
        return await _discovery.GetAvailableCatalogsAsync(cancellationToken);
    }

    /// <summary>
    /// Removes an item from the resolved user's Continue Watching state across both Mediarow's virtual
    /// resume tracker and Jellyfin's native UserData (without altering Played/favorite state).
    /// </summary>
    [HttpDelete("ContinueWatching/{itemId:guid}")]
    public IActionResult RemoveFromContinueWatching(
        [FromRoute] Guid itemId,
        [FromQuery] Guid userId = default,
        CancellationToken cancellationToken = default)
    {
        if (itemId == Guid.Empty)
        {
            return BadRequest(new { Error = "Item id is required." });
        }

        UserAccessResult access = _guard.Resolve(User, userId);
        if (!access.Succeeded)
        {
            return Deny(access.Failure);
        }

        UserSessionContext session = access.Context!;
        Guid targetUserId = session.UserId;
        User? targetUser = _userManager?.GetUserById(targetUserId);

        BaseItem? directNative = _libraryManager?.GetItemById(itemId);
        bool directNativeVisible = directNative != null && CanViewNative(session, directNative);
        BaseItemDto? tracked = _resumeTracker.GetTrackedItem(targetUserId, itemId);
        BaseItemDto? cached = _itemCache.GetItem(itemId);
        bool cachedVisible = cached != null && _guard.CanView(session, cached);

        BaseItemDto? identity = directNativeVisible
            ? VirtualPlaybackProgressFilter.BuildNativeIdentity(directNative!, _libraryManager)
            : tracked ?? (cachedVisible ? cached : null);

        var relatedIds = new HashSet<Guid> { itemId };
        var nativeTargets = new List<BaseItem>();
        if (directNativeVisible)
        {
            nativeTargets.Add(directNative!);
        }
        else if (directNative == null && identity != null)
        {
            foreach (BaseItem matched in FindMatchingNativeItems(identity))
            {
                if (CanViewNative(session, matched))
                {
                    nativeTargets.Add(matched);
                }
            }
        }

        foreach (BaseItem nativeItem in nativeTargets)
        {
            relatedIds.Add(nativeItem.Id);
            BaseItemDto nativeIdentity = VirtualPlaybackProgressFilter.BuildNativeIdentity(nativeItem, _libraryManager);
            identity ??= nativeIdentity;
            foreach (Guid matchedVirtualId in _resumeTracker.GetMatchingItemIds(targetUserId, nativeIdentity))
            {
                relatedIds.Add(matchedVirtualId);
            }

            ClearNativeResumePosition(targetUser, nativeItem, cancellationToken);

            if (nativeItem is Series nativeSeries && _libraryManager != null)
            {
                foreach (Episode episode in _libraryManager.GetItemList(new InternalItemsQuery
                {
                    ParentId = nativeSeries.Id,
                    Recursive = true,
                    IncludeItemTypes = [BaseItemKind.Episode]
                }).OfType<Episode>())
                {
                    if (episode.IsMissingEpisode || !CanViewNative(session, episode))
                    {
                        continue;
                    }

                    UserItemData? episodeData = targetUser != null && _userDataManager != null
                        ? _userDataManager.GetUserData(targetUser, episode)
                        : null;
                    if (episodeData is { PlaybackPositionTicks: > 0 })
                    {
                        episodeData.PlaybackPositionTicks = 0;
                        _userDataManager!.SaveUserData(targetUser!, episode, episodeData, UserDataSaveReason.UpdateUserData, cancellationToken);
                        relatedIds.Add(episode.Id);
                        BaseItemDto episodeIdentity = VirtualPlaybackProgressFilter.BuildNativeIdentity(episode, _libraryManager);
                        foreach (Guid matchedEpisodeId in _resumeTracker.GetMatchingItemIds(targetUserId, episodeIdentity))
                        {
                            relatedIds.Add(matchedEpisodeId);
                        }
                    }
                }
            }
        }

        _resumeTracker.DismissResumeItems(targetUserId, itemId, identity, relatedIds);
        if (directNative == null || directNativeVisible)
        {
            _preferenceStore.HideContinueWatching(targetUserId, relatedIds);
        }

        return NoContent();
    }

    /// <summary>
    /// Non-destructively hides an item from the resolved user's Continue Watching row
    /// (preserving native playback position and auto-restoring when played again).
    /// </summary>
    [HttpPost("ContinueWatching/Hide/{itemId:guid}")]
    public IActionResult HideFromContinueWatching(
        [FromRoute] Guid itemId,
        [FromQuery] Guid userId = default)
    {
        if (itemId == Guid.Empty)
        {
            return BadRequest(new { Success = false, Error = "Item id is required." });
        }

        UserAccessResult access = _guard.Resolve(User, userId);
        if (!access.Succeeded)
        {
            return Deny(access.Failure);
        }

        UserSessionContext session = access.Context!;
        Guid targetUserId = session.UserId;

        BaseItem? directNative = _libraryManager?.GetItemById(itemId);
        if (directNative != null && !CanViewNative(session, directNative))
        {
            return NotFound(new { Success = false, Error = "Item not found or not accessible." });
        }

        BaseItemDto? tracked = _resumeTracker.GetTrackedItem(targetUserId, itemId);
        BaseItemDto? cached = _itemCache.GetItem(itemId);
        bool cachedVisible = cached != null && _guard.CanView(session, cached);
        if (directNative == null && tracked == null && !cachedVisible)
        {
            return NotFound(new { Success = false, Error = "Item not found or not accessible." });
        }

        BaseItemDto? identity = directNative != null
            ? VirtualPlaybackProgressFilter.BuildNativeIdentity(directNative, _libraryManager)
            : tracked ?? cached;

        var hiddenIds = new HashSet<Guid> { itemId };
        if (identity != null)
        {
            foreach (Guid matchedVirtualId in _resumeTracker.GetMatchingItemIds(targetUserId, identity))
            {
                hiddenIds.Add(matchedVirtualId);
            }

            if (directNative == null)
            {
                foreach (BaseItem matchedNative in FindMatchingNativeItems(identity))
                {
                    if (CanViewNative(session, matchedNative))
                    {
                        hiddenIds.Add(matchedNative.Id);
                    }
                }
            }
        }

        _preferenceStore.HideContinueWatching(targetUserId, hiddenIds);
        _resumeTracker.DismissResumeItems(targetUserId, itemId, identity, hiddenIds);
        if (Response != null)
        {
            Response.Headers.CacheControl = "no-store";
        }
        return Ok(new { Success = true, ItemId = itemId });
    }

    /// <summary>
    /// Non-destructively hides a series/episode from the resolved user's global Next Up row
    /// (preserving watch history and auto-restoring when played again).
    /// </summary>
    [HttpPost("NextUp/Hide/{itemId:guid}")]
    public IActionResult HideFromNextUp(
        [FromRoute] Guid itemId,
        [FromQuery] Guid userId = default)
    {
        if (itemId == Guid.Empty)
        {
            return BadRequest(new { Success = false, Error = "Item id is required." });
        }

        UserAccessResult access = _guard.Resolve(User, userId);
        if (!access.Succeeded)
        {
            return Deny(access.Failure);
        }

        UserSessionContext session = access.Context!;
        Guid targetUserId = session.UserId;

        BaseItem? directNative = _libraryManager?.GetItemById(itemId);
        if (directNative != null && !CanViewNative(session, directNative))
        {
            return NotFound(new { Success = false, Error = "Item not found or not accessible." });
        }

        BaseItemDto? cached = directNative == null ? _itemCache.GetItem(itemId) : null;
        bool cachedVisible = cached != null && _guard.CanView(session, cached);
        if (directNative == null && !cachedVisible)
        {
            return NotFound(new { Success = false, Error = "Item not found or not accessible." });
        }

        var hiddenIds = new HashSet<Guid> { itemId };
        if (directNative is Episode nativeEpisode && nativeEpisode.SeriesId != Guid.Empty)
        {
            hiddenIds.Add(nativeEpisode.SeriesId);
        }
        else if (cached?.SeriesId is Guid cachedSeriesId && cachedSeriesId != Guid.Empty)
        {
            hiddenIds.Add(cachedSeriesId);
        }

        _preferenceStore.HideNextUp(targetUserId, hiddenIds);
        if (Response != null)
        {
            Response.Headers.CacheControl = "no-store";
        }
        return Ok(new { Success = true, ItemId = itemId });
    }

    /// <summary>
    /// Hides a series/episode from the resolved user's global Next Up row (auto-restored when played again)
    /// without altering Played/favorite state or affecting other users.
    /// </summary>
    [HttpDelete("NextUp/{itemId:guid}")]
    public IActionResult RemoveFromNextUp(
        [FromRoute] Guid itemId,
        [FromQuery] Guid userId = default,
        CancellationToken cancellationToken = default)
    {
        if (itemId == Guid.Empty)
        {
            return BadRequest(new { Error = "Item id is required." });
        }

        UserAccessResult access = _guard.Resolve(User, userId);
        if (!access.Succeeded)
        {
            return Deny(access.Failure);
        }

        UserSessionContext session = access.Context!;
        Guid targetUserId = session.UserId;
        User? targetUser = _userManager?.GetUserById(targetUserId);

        BaseItem? directNative = _libraryManager?.GetItemById(itemId);
        if (directNative != null && !CanViewNative(session, directNative))
        {
            return NoContent();
        }

        var hiddenIds = new HashSet<Guid> { itemId };
        if (directNative != null)
        {
            if (directNative is Episode nativeEpisode)
            {
                if (nativeEpisode.SeriesId != Guid.Empty)
                {
                    hiddenIds.Add(nativeEpisode.SeriesId);
                }

                ClearNativeResumePosition(targetUser, nativeEpisode, cancellationToken);
                BaseItemDto epIdentity = VirtualPlaybackProgressFilter.BuildNativeIdentity(nativeEpisode, _libraryManager);
                _resumeTracker.DismissResumeItems(targetUserId, nativeEpisode.Id, epIdentity, [nativeEpisode.Id]);
            }
            else if (directNative is Series nativeSeries)
            {
                hiddenIds.Add(nativeSeries.Id);
            }
        }
        else
        {
            BaseItemDto? cached = _itemCache.GetItem(itemId);
            if (cached != null && _guard.CanView(session, cached) &&
                cached.SeriesId is Guid cachedSeriesId && cachedSeriesId != Guid.Empty)
            {
                hiddenIds.Add(cachedSeriesId);
            }
        }

        _preferenceStore.HideNextUp(targetUserId, hiddenIds);
        return NoContent();
    }

    private void ClearNativeResumePosition(User? user, BaseItem nativeItem, CancellationToken cancellationToken)
    {
        if (user == null || _userDataManager == null)
        {
            return;
        }

        UserItemData? userData = _userDataManager.GetUserData(user, nativeItem);
        if (userData is { PlaybackPositionTicks: > 0 })
        {
            userData.PlaybackPositionTicks = 0;
            _userDataManager.SaveUserData(user, nativeItem, userData, UserDataSaveReason.UpdateUserData, cancellationToken);
        }
    }

    private IEnumerable<BaseItem> FindMatchingNativeItems(BaseItemDto identity)
    {
        if (_libraryManager == null)
        {
            yield break;
        }

        if (identity.Type is BaseItemKind.Movie or BaseItemKind.Series)
        {
            BaseItem? found = FindLibraryItemByIdentity(identity);
            if (found != null)
            {
                yield return found;
            }
            yield break;
        }

        if (identity.Type == BaseItemKind.Episode &&
            identity.ParentIndexNumber is int seasonNumber &&
            identity.IndexNumber is int episodeNumber)
        {
            Series? series = FindEpisodeSeries(identity);
            if (series == null)
            {
                yield break;
            }

            foreach (Episode episode in _libraryManager.GetItemList(new InternalItemsQuery
            {
                ParentId = series.Id,
                Recursive = true,
                IncludeItemTypes = [BaseItemKind.Episode]
            }).OfType<Episode>())
            {
                if (!episode.IsMissingEpisode &&
                    episode.SeriesId == series.Id &&
                    episode.ParentIndexNumber == seasonNumber &&
                    episode.IndexNumber == episodeNumber)
                {
                    yield return episode;
                }
            }
        }
    }

    private BaseItem? FindLibraryItemByIdentity(BaseItemDto item)
    {
        if (_persistenceService != null)
        {
            return _persistenceService.FindExistingLibraryItem(item);
        }

        if (_libraryManager == null || item.ProviderIds == null || item.ProviderIds.Count == 0)
        {
            return null;
        }

        var lookupIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string provider in new[] { "Imdb", "Tmdb", "Tvdb", "AniList" })
        {
            if (item.ProviderIds.TryGetValue(provider, out string? value) && !string.IsNullOrWhiteSpace(value))
            {
                lookupIds[provider] = value.Trim();
            }
        }

        if (lookupIds.Count == 0)
        {
            return null;
        }

        return _libraryManager.GetItemsResult(new InternalItemsQuery
        {
            HasAnyProviderId = lookupIds,
            Recursive = true,
            IncludeItemTypes = [item.Type],
            Limit = 1
        }).Items.FirstOrDefault();
    }

    private Series? FindEpisodeSeries(BaseItemDto episode)
    {
        if (episode.SeriesId is Guid seriesId && seriesId != Guid.Empty)
        {
            if (_libraryManager?.GetItemById(seriesId) is Series native)
            {
                return native;
            }

            if (_itemCache.GetItem(seriesId) is { Type: BaseItemKind.Series } cachedSeries &&
                FindLibraryItemByIdentity(cachedSeries) is Series matched)
            {
                return matched;
            }
        }

        if (episode.ProviderIds == null || episode.ProviderIds.Count == 0)
        {
            return null;
        }

        var seriesProviders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string provider in new[] { "Imdb", "Tvdb", "Tmdb", "AniList" })
        {
            if (episode.ProviderIds.TryGetValue("Series" + provider, out string? value) && !string.IsNullOrWhiteSpace(value))
            {
                seriesProviders[provider] = value.Trim();
            }
        }

        return seriesProviders.Count == 0
            ? null
            : FindLibraryItemByIdentity(new BaseItemDto { Type = BaseItemKind.Series, ProviderIds = seriesProviders }) as Series;
    }

    private bool CanViewNative(UserSessionContext session, BaseItem item)
    {
        User? user = _userManager?.GetUserById(session.UserId);
        return _guard.CanView(session, new BaseItemDto
        {
            Id = item.Id,
            Type = item switch
            {
                Movie => BaseItemKind.Movie,
                Series => BaseItemKind.Series,
                Season => BaseItemKind.Season,
                Episode => BaseItemKind.Episode,
                _ => item.GetBaseItemKind()
            }
        }) && (_userManager == null || (user != null && item.IsVisible(user, false) && item.IsVisibleStandalone(user)));
    }

    private BaseItemDto ProjectForUser(BaseItemDto item, IReadOnlyDictionary<Guid, long> resumeTicks)
    {
        if (!_itemCache.HasItem(item.Id))
        {
            // Library DTOs are built by Jellyfin for this user; untracked virtual snapshots are already per-user copies.
            return item;
        }

        // Virtual items carry user state only from this user's resume tracker.
        UserItemDataDto? userData = resumeTicks.TryGetValue(item.Id, out long ticks)
            ? new UserItemDataDto
            {
                Key = item.Id.ToString("N"),
                PlaybackPositionTicks = ticks,
                LastPlayedDate = item.UserData?.LastPlayedDate
            }
            : null;

        return VirtualItemProjection.ForUser(item, userData);
    }

    private ActionResult Deny(UserAccessFailure failure) => failure switch
    {
        UserAccessFailure.Unauthenticated => Unauthorized(),
        UserAccessFailure.UnknownUser => NotFound(new { Error = "User not found." }),
        _ => Forbid()
    };

    [HttpGet("UserSettings")]
    public ActionResult<object> GetUserSettings([FromQuery] Guid userId)
    {
        UserAccessResult access = _guard.Resolve(User, userId);
        if (!access.Succeeded)
        {
            return Deny(access.Failure);
        }

        Guid effectiveUserId = access.Context!.UserId;
        _bootstrapper.RegisterConfiguredSections();
        UserHomePreferences saved = _preferenceStore.Get(effectiveUserId);
        return new
        {
            UserId = effectiveUserId,
            EnabledSections = _manager.GetSections()
                .Where(section => !saved.IsSectionHidden(section.Id))
                .Select(section => section.Id)
                .ToArray()
        };
    }

    [HttpPost("UserSettings")]
    public IActionResult UpdateUserSettings([FromBody] HomeSectionUserSettings settings)
    {
        UserAccessResult access = _guard.Resolve(User, settings.UserId);
        if (!access.Succeeded)
        {
            return Deny(access.Failure);
        }

        _bootstrapper.RegisterConfiguredSections();
        _preferenceStore.SetEnabledSections(
            access.Context!.UserId,
            settings.EnabledSections,
            _manager.GetSections().Select(section => section.Id));
        return Ok();
    }

    private IActionResult GetEmbeddedAsset(string assetName, string contentType)
    {
        string resourceName = $"Jellyfin.Plugin.Mediarow.Web.{assetName}";
        Stream? stream = typeof(MediarowHomeController).Assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            return NotFound();
        }

        return File(stream, contentType);
    }

    public sealed class HomeSectionInfo
    {
        public string Id { get; init; } = string.Empty;
        public string DisplayTitle { get; init; } = string.Empty;
        public int Order { get; init; }
        public int Limit { get; init; }
        public string? Route { get; init; }
        public string? AdditionalData { get; init; }
    }

    public sealed class HomeSectionsResult : QueryResult<HomeSectionInfo>
    {
        public HomeSectionsResult(IReadOnlyList<HomeSectionInfo> items) : base(items)
        {
        }

        public bool HomeRowsEnabled { get; init; } = true;

        public IReadOnlyList<string> ContentCategories { get; init; } = Array.Empty<string>();
    }

    public sealed class HomeSectionUserSettings
    {
        public Guid UserId { get; init; }
        public IReadOnlyList<string> EnabledSections { get; init; } = Array.Empty<string>();
    }
}
