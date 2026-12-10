using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.HomeScreen;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Jellyfin.Plugin.Mediarow.Tests.AioStreamsPlaybackTests;

namespace Jellyfin.Plugin.Mediarow.Tests;

[Collection("FinalAuditRegression")]
public sealed class GlobalFilterAndAuthorizationHardeningTests : IDisposable
{
    private readonly MediarowPlugin? _originalPlugin = MediarowPlugin.Instance;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mediarow-p4-hardening-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void AddNotInterested_DoesNotLeakMetadataForHiddenNativeOrBlockedVirtualItems()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var child = new User("child", "test", "test") { Id = Guid.NewGuid(), MaxParentalRatingScore = 10 };
        child.SetPermission(PermissionKind.EnableAllFolders, true);

        var hiddenNative = new HiddenMovie
        {
            Id = Guid.NewGuid(),
            Name = "Secret Adult Film",
            ProductionYear = 2024,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt9999999" }
        };
        var blockedVirtual = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "Restricted Virtual Film",
            Type = BaseItemKind.Movie,
            OfficialRating = "R",
            ProductionYear = 2024,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt8888888" }
        };
        var allowedVirtual = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "Family Film",
            Type = BaseItemKind.Movie,
            OfficialRating = "PG",
            ProductionYear = 2023,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1111111" }
        };
        cache.StoreItem(blockedVirtual);
        cache.StoreItem(allowedVirtual);

        var library = Proxy<ILibraryManager>.Create((method, args) => method.Name == "GetItemById"
            ? ((Guid)args![0]! == hiddenNative.Id ? hiddenNative : null)
            : throw new NotSupportedException(method.Name));
        var users = Proxy<IUserManager>.Create((method, _) => method.Name == "GetUserById" ? child : throw new NotSupportedException(method.Name));
        var localization = Proxy<ILocalizationManager>.Create((method, args) => method.Name == "GetRatingScore"
            ? ((string)args![0]!).ToUpperInvariant() switch
            {
                "PG" => new ParentalRatingScore(10, null),
                "R" => new ParentalRatingScore(17, null),
                _ => null
            }
            : throw new NotSupportedException(method.Name));

        var guard = new UserPermissionGuard(users, library, localization, cache, memory);
        var store = new UserPreferenceStore(_root, NullLogger<UserPreferenceStore>.Instance);
        var manager = new HomeSectionManager(memory, NullLogger<HomeSectionManager>.Instance, store);
        var controller = new UserPreferencesController(store, manager, null!, guard, cache, library)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, child.Id.ToString())], "test"))
                }
            }
        };

        var hiddenResult = controller.AddNotInterested(hiddenNative.Id).Value!;
        Assert.Equal(hiddenNative.Id, hiddenResult.ItemId);
        Assert.Null(hiddenResult.Name);
        Assert.Null(hiddenResult.Type);
        Assert.Null(hiddenResult.ProductionYear);
        Assert.Empty(hiddenResult.ProviderIds);

        var blockedResult = controller.AddNotInterested(blockedVirtual.Id).Value!;
        Assert.Equal(blockedVirtual.Id, blockedResult.ItemId);
        Assert.Null(blockedResult.Name);
        Assert.Empty(blockedResult.ProviderIds);

        var allowedResult = controller.AddNotInterested(allowedVirtual.Id).Value!;
        Assert.Equal("Family Film", allowedResult.Name);
        Assert.Equal(2023, allowedResult.ProductionYear);
        Assert.Equal("tt1111111", allowedResult.ProviderIds["Imdb"]);
    }

    [Fact]
    public void UserPermissionGuard_SeparatesTvAndAnimeAndCachesVirtualFoldersPerRequest()
    {
        var tvOnly = new ParentalRuleSet { CanBrowseVirtualMovies = false, CanBrowseVirtualSeries = true, CanBrowseVirtualAnime = false };
        var animeOnly = new ParentalRuleSet { CanBrowseVirtualMovies = false, CanBrowseVirtualSeries = false, CanBrowseVirtualAnime = true };
        var tvShow = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Series, OfficialRating = "G", Genres = ["Drama"] };
        var animeShow = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Series, OfficialRating = "G", Genres = ["Anime"] };
        ParentalRatingScore? Score(string r) => new(0, null);

        Assert.True(UserPermissionGuard.IsVirtualItemAllowed(tvShow, tvOnly, Score));
        Assert.False(UserPermissionGuard.IsVirtualItemAllowed(animeShow, tvOnly, Score));
        Assert.False(UserPermissionGuard.IsVirtualItemAllowed(tvShow, animeOnly, Score));
        Assert.True(UserPermissionGuard.IsVirtualItemAllowed(animeShow, animeOnly, Score));

        Assert.True(AppLibraryFilter.IsLibraryAllowed(tvOnly, new AppLibraryDefinition(Guid.NewGuid(), "TV", "s", "Series", CollectionType.tvshows, 0)));
        Assert.False(AppLibraryFilter.IsLibraryAllowed(tvOnly, new AppLibraryDefinition(Guid.NewGuid(), "Anime", "s", "Anime", CollectionType.tvshows, 1)));
        Assert.False(AppLibraryFilter.IsLibraryAllowed(tvOnly, new AppLibraryDefinition(Guid.NewGuid(), "Movies", "s", "Movies", CollectionType.movies, 2)));
        Assert.True(AppLibraryFilter.IsLibraryAllowed(animeOnly, new AppLibraryDefinition(Guid.NewGuid(), "Anime", "s", "Anime", CollectionType.tvshows, 1)));

        // Per-request caching avoids duplicate GetVirtualFolders calls while still honoring live disablement.
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var restricted = new User("restricted", "test", "test") { Id = Guid.NewGuid() };
        restricted.SetPermission(PermissionKind.EnableAllFolders, false);

        var virtualFolderCalls = 0;
        var library = Proxy<ILibraryManager>.Create((method, _) => method.Name == "GetVirtualFolders"
            ? CountFolders()
            : throw new NotSupportedException(method.Name));
        List<VirtualFolderInfo> CountFolders() { virtualFolderCalls++; return []; }
        var users = Proxy<IUserManager>.Create((method, _) => method.Name == "GetUserById" ? restricted : throw new NotSupportedException(method.Name));
        var httpContext = new DefaultHttpContext();
        var accessor = Proxy<IHttpContextAccessor>.Create((method, _) => method.Name == "get_HttpContext" ? httpContext : null);
        var guard = new UserPermissionGuard(users, library, null!, cache, memory, accessor);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, restricted.Id.ToString())], "test"));

        Assert.True(guard.Resolve(principal).Succeeded);
        Assert.True(guard.Resolve(principal).Succeeded);
        Assert.True(guard.Resolve(principal).Succeeded);
        Assert.Equal(1, virtualFolderCalls);

        // Mid-request account disablement must immediately fail closed.
        restricted.SetPermission(PermissionKind.IsDisabled, true);
        Assert.Equal(UserAccessFailure.Forbidden, guard.Resolve(principal).Failure);
    }

    [Fact]
    public async Task SearchActionFilter_BypassesParentScopedSearchesAndUnauthorizedUsers()
    {
        InstallPluginConfig(new PluginConfiguration
        {
            Enabled = true,
            EnablePersistence = true,
            CatalogProvider = CatalogProvider.StremioAddon,
            StremioCatalogUrl = "https://stremio.test"
        });
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var restricted = new User("restricted", "test", "test") { Id = Guid.NewGuid() };
        restricted.SetPermission(PermissionKind.EnableAllFolders, false);

        var library = Proxy<ILibraryManager>.Create((method, _) => method.Name == "GetVirtualFolders"
            ? new List<VirtualFolderInfo>()
            : throw new NotSupportedException(method.Name));
        var users = Proxy<IUserManager>.Create((method, _) => method.Name == "GetUserById" ? restricted : throw new NotSupportedException(method.Name));
        var guard = new UserPermissionGuard(users, library, null!, cache, memory);
        var direct = new DirectCatalogProvider(null!, null!, NullLogger<DirectCatalogProvider>.Instance);
        var stremio = new StremioCatalogProvider(null!, memory, NullLogger<StremioCatalogProvider>.Instance);
        var mediarow = new MediarowService(null!, direct, stremio, null!, library, memory, NullLogger<MediarowService>.Instance);
        var filter = new SearchActionFilter(mediarow, null!, guard, NullLogger<SearchActionFilter>.Instance);

        // 1. Parent-scoped search (inside a specific real library) must not rewrite startIndex/limit.
        var parentArgs = new Dictionary<string, object?>
        {
            ["searchTerm"] = "matrix",
            ["parentId"] = Guid.NewGuid(),
            ["startIndex"] = 10,
            ["limit"] = 20
        };
        var parentCtx = BuildContext("Items", "GetItems", parentArgs, restricted.Id);
        var nextCalled = false;
        await filter.OnActionExecutionAsync(parentCtx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(parentCtx, [], new object()) { Result = new OkObjectResult(new QueryResult<BaseItemDto>()) });
        });
        Assert.True(nextCalled);
        Assert.Equal(10, parentCtx.ActionArguments["startIndex"]);
        Assert.Equal(20, parentCtx.ActionArguments["limit"]);

        // 2. Restricted user with zero virtual library access must bypass catalog lookup and keep pagination intact.
        var restrictedArgs = new Dictionary<string, object?>
        {
            ["searchTerm"] = "matrix",
            ["startIndex"] = 5,
            ["limit"] = 15
        };
        var restrictedCtx = BuildContext("Items", "GetItems", restrictedArgs, restricted.Id);
        nextCalled = false;
        await filter.OnActionExecutionAsync(restrictedCtx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(restrictedCtx, [], new object()) { Result = new OkObjectResult(new QueryResult<BaseItemDto>()) });
        });
        Assert.True(nextCalled);
        Assert.Equal(5, restrictedCtx.ActionArguments["startIndex"]);
        Assert.Equal(15, restrictedCtx.ActionArguments["limit"]);
    }

    [Fact]
    public async Task AioStreamsPlaybackFilter_DoesNotProbeUpstreamForHiddenNativeStrmItem()
    {
        InstallPluginConfig(new PluginConfiguration
        {
            Enabled = true,
            EnablePersistence = true,
            StreamProvider = StreamProvider.AIOStreams,
            AIOStreamsUrl = "https://addon.test/private"
        });
        Directory.CreateDirectory(_root);
        var strmPath = Path.Combine(_root, "hidden.strm");
        await File.WriteAllTextAsync(strmPath, "mediarow://movie/tt1234567");
        var hiddenMovie = new HiddenMovie { Id = Guid.NewGuid(), Path = strmPath, ProviderIds = new() { ["Imdb"] = "tt1234567" } };
        var child = new User("child", "test", "test") { Id = Guid.NewGuid() };
        child.SetPermission(PermissionKind.EnableAllFolders, true);

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var library = Proxy<ILibraryManager>.Create((method, args) => method.Name == "GetItemById"
            ? ((Guid)args![0]! == hiddenMovie.Id ? hiddenMovie : null)
            : throw new NotSupportedException(method.Name));
        var users = Proxy<IUserManager>.Create((method, _) => method.Name == "GetUserById" ? child : throw new NotSupportedException(method.Name));
        var guard = new UserPermissionGuard(users, library, null!, cache, memory);

        var upstreamCalls = 0;
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");
        using var handler = new CountingHandler(_ =>
        {
            upstreamCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"streams":[]}""") });
        });
        var httpFactory = Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(handler, disposeHandler: false));
        var client = new AIOStreamsClient(httpFactory, memory, NullLogger<AIOStreamsClient>.Instance);
        var provider = new DynamicAioStreamsMediaSourceProvider(
            client, library, null!, memory, NullLogger<DynamicAioStreamsMediaSourceProvider>.Instance,
            cache, new AioStreamsHttpRelay(memory, host));

        var filter = new AioStreamsPlaybackFilter(
            library, provider, NullLogger<AioStreamsPlaybackFilter>.Instance,
            cache, null, guard, users);

        var ctx = BuildContext("MediaInfo", "GetPostedPlaybackInfo", new() { ["itemId"] = hiddenMovie.Id }, child.Id);
        var nextCalled = false;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(ctx, [], new object()) { Result = new ForbidResult() });
        });

        Assert.True(nextCalled);
        Assert.Equal(0, upstreamCalls);
    }

    [Fact]
    public async Task SkipSegmentFilter_SkipsExternalLookupsWhenIntroAndOutroAlreadyExistOrPluginDisabled()
    {
        var httpCalls = 0;
        using var handler = new CountingHandler(_ =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"recap":{"start_ms":0,"end_ms":20000},"intro":{"start_ms":30000,"end_ms":60000},"outro":{"start_ms":1200000,"end_ms":1260000}}""", Encoding.UTF8, "application/json")
            });
        });
        var httpFactory = Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(handler, disposeHandler: false));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var service = new SkipSegmentService(httpFactory, memory, null, NullLogger<SkipSegmentService>.Instance);

        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Imdb"] = "tt1234567" } };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1, RunTimeTicks = TimeSpan.FromMinutes(22).Ticks };
        var library = Proxy<ILibraryManager>.Create((method, args) => method.Name == "GetItemById"
            ? ((Guid)args![0]! == series.Id ? series : (Guid)args[0]! == episode.Id ? episode : null)
            : null);

        // 1. Plugin disabled -> does not set HasSegments on PlaybackInfo.
        var disabledFilter = new SkipSegmentFilter(library, service, cache) { Config = new PluginConfiguration { Enabled = false, EnableOnlineSkipSegments = true } };
        var playback = new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = "s1", HasSegments = false }] };
        var pbCtx = BuildContext("MediaInfo", "GetPostedPlaybackInfo", new() { ["itemId"] = episode.Id }, Guid.NewGuid());
        await disabledFilter.OnActionExecutionAsync(pbCtx, () => Task.FromResult(new ActionExecutedContext(pbCtx, [], new object()) { Result = new OkObjectResult(playback) }));
        Assert.False(playback.MediaSources[0].HasSegments);
        Assert.Equal(0, httpCalls);

        // 2. Intro Skipper already supplied Intro and Outro -> zero external HTTP calls when Recap wasn't explicitly requested.
        var enabledFilter = new SkipSegmentFilter(library, service, cache) { Config = new PluginConfiguration { Enabled = true, EnableOnlineSkipSegments = true } };
        var introSkipperSegments = new[]
        {
            new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = episode.Id, Type = MediaSegmentType.Intro, StartTicks = 10, EndTicks = 20 },
            new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = episode.Id, Type = MediaSegmentType.Outro, StartTicks = 100, EndTicks = 200 }
        };
        var skipped = await enabledFilter.AddSegmentsAsync(episode, introSkipperSegments, null, CancellationToken.None);
        Assert.Null(skipped);
        Assert.Equal(0, httpCalls);

        // 3. Explicit Recap request still fetches Recap while preserving Intro Skipper's Intro & Outro.
        var withRecap = await enabledFilter.AddSegmentsAsync(episode, introSkipperSegments, new HashSet<MediaSegmentType> { MediaSegmentType.Recap }, CancellationToken.None);
        Assert.NotNull(withRecap);
        Assert.Equal(1, httpCalls);
        Assert.Contains(withRecap!, s => s.Type == MediaSegmentType.Recap);
        Assert.Contains(withRecap!, s => s.Type == MediaSegmentType.Intro && s.StartTicks == 10);
        Assert.Contains(withRecap!, s => s.Type == MediaSegmentType.Outro && s.StartTicks == 100);
    }

    [Fact]
    public async Task LanguageTrackChangeConsumer_IgnoresStartupAutomatedSwitchesAndRemembersLaterManualSwitches()
    {
        var clock = new FakeClock();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var user = new User("viewer", "test", "test") { Id = Guid.NewGuid() };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = Guid.NewGuid(), SeriesName = "Show" };
        var streams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Audio, Index = 1, Language = "eng" },
            new() { Type = MediaStreamType.Audio, Index = 2, Language = "jpn" },
            new() { Type = MediaStreamType.Audio, Index = 3, Language = "fra" }
        };
        var media = Proxy<IMediaSourceManager>.Create((method, _) => method.Name == "GetMediaStreams" ? streams : throw new NotSupportedException(method.Name));
        var config = new PluginConfiguration
        {
            Enabled = true,
            UserLanguagePreferences = [new UserLanguagePreference { UserId = user.Id.ToString("N"), RememberSeriesChoices = true }]
        };
        var saves = 0;
        var consumer = new LanguageTrackChangeConsumer(memory, media, NullLogger<LanguageTrackChangeConsumer>.Instance)
        {
            Config = config,
            SaveConfiguration = () => saves++,
            StartupGrace = TimeSpan.FromSeconds(5),
            Clock = clock
        };

        var sessionId = "session-" + Guid.NewGuid().ToString("N");
        var sessions = Proxy<ISessionManager>.Create((_, _) => null);
        PlaybackProgressEventArgs Progress(int audio) => new()
        {
            Item = episode,
            Users = [user],
            Session = new SessionInfo(sessions, NullLogger.Instance)
            {
                Id = sessionId,
                PlayState = new PlayerStateInfo { AudioStreamIndex = audio, SubtitleStreamIndex = -1 }
            }
        };

        try
        {
            // Initial report at t=0
            await consumer.OnEvent(Progress(1));
            Assert.Equal(0, saves);

            // Switch at t=2s (within 5s startup grace, e.g., Language Failover auto-switch) -> ignored.
            clock.Advance(TimeSpan.FromSeconds(2));
            await consumer.OnEvent(Progress(2));
            Assert.Equal(0, saves);
            Assert.Empty(config.UserLanguagePreferences[0].SeriesOverrides);

            // Manual user switch at t=10s -> remembered and saved under lock.
            clock.Advance(TimeSpan.FromSeconds(8));
            await consumer.OnEvent(Progress(3));
            Assert.Equal(1, saves);
            var savedOverride = Assert.Single(config.UserLanguagePreferences[0].SeriesOverrides);
            Assert.Equal(["fr"], savedOverride.AudioLanguages);
        }
        finally
        {
            await consumer.OnEvent(new PlaybackStopEventArgs
            {
                Session = new SessionInfo(sessions, NullLogger.Instance) { Id = sessionId }
            });
        }
    }

    [Fact]
    public async Task EpisodeSyncService_SkipsNormalSeriesOutsidePersistenceRootsWithoutDiskScan()
    {
        Directory.CreateDirectory(_root);
        var outsideSeriesPath = Path.Combine(_root, "normal-library", "Local Show");
        Directory.CreateDirectory(outsideSeriesPath);
        await File.WriteAllTextAsync(Path.Combine(outsideSeriesPath, "S01E01.strm"), "mediarow://tv/tt1234567/1/1");

        var config = new PluginConfiguration
        {
            SeriesLibraryPath = Path.Combine(_root, "mediarow-tv"),
            AnimeLibraryPath = Path.Combine(_root, "mediarow-anime")
        };
        var paths = Proxy<IApplicationPaths>.Create((_, _) => _root);
        var sync = new TestEpisodeSyncService(paths, config);

        var normalSeries = new Series { Id = Guid.NewGuid(), Name = "Local Show", Path = outsideSeriesPath };
        var result = await sync.SyncSeriesAsync(normalSeries, EpisodeSyncTrigger.PageOpen, CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public void SeriesResumeResolver_ScopedOverloadFiltersToRequestedNextUpSeries()
    {
        var user = new User("viewer", "test", "test");
        var seriesA = Guid.NewGuid();
        var seriesB = Guid.NewGuid();
        var epA = new Episode { Id = Guid.NewGuid(), SeriesId = seriesA };
        var epB = new Episode { Id = Guid.NewGuid(), SeriesId = seriesB };
        var queriedSeries = new List<Guid[]>();

        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            var query = (InternalItemsQuery)args![0]!;
            if (query.IsResumable == true)
            {
                queriedSeries.Add(query.AncestorIds);
                return new List<BaseItem> { epA, epB };
            }
            return new List<BaseItem>();
        });
        var userData = Proxy<IUserDataManager>.Create((_, _) => new UserItemData { Key = "k", LastPlayedDate = DateTime.UtcNow });
        var resolver = new SeriesResumeResolver(library, userData);

        var result = resolver.FindResumeEpisodes(user, [seriesA]);
        Assert.Equal([seriesA], Assert.Single(queriedSeries));
        Assert.Same(epA, Assert.Single(result).Value);
        Assert.Empty(resolver.FindResumeEpisodes(user, Array.Empty<Guid>()));
    }

    public void Dispose()
    {
        typeof(MediarowPlugin).GetProperty(nameof(MediarowPlugin.Instance), BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, _originalPlugin);
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void InstallPluginConfig(PluginConfiguration config)
    {
        Directory.CreateDirectory(_root);
        var paths = Proxy<IApplicationPaths>.Create((_, _) => _root);
        new TestPlugin(paths, Proxy<IXmlSerializer>.Create((_, _) => null), config).SetConfig();
    }

    private static ActionExecutingContext BuildContext(string controller, string action, Dictionary<string, object?> args, Guid userId)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, userId.ToString())], "test"))
        };
        var actionContext = new ActionContext(http, new RouteData(),
            new ControllerActionDescriptor { ControllerName = controller, ActionName = action });
        return new ActionExecutingContext(actionContext, [], args, new object());
    }

    private sealed class HiddenMovie : Movie
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => false;
        public override bool IsVisibleStandalone(User user) => false;
    }

    private sealed class TestPlugin(IApplicationPaths paths, IXmlSerializer serializer, PluginConfiguration config)
        : MediarowPlugin(paths, serializer, NullLogger<MediarowPlugin>.Instance)
    {
        public void SetConfig() => Configuration = config;
    }

    private sealed class CountingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class TestEpisodeSyncService(IApplicationPaths paths, PluginConfiguration config)
        : EpisodeSyncService(null!, null!, null!, null!, null!, null!, paths, NullLogger<EpisodeSyncService>.Instance)
    {
        protected override PluginConfiguration Config => config;
    }
}
