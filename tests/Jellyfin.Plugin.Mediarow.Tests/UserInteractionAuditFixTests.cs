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
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

[CollectionDefinition("UserInteractionAuditFix", DisableParallelization = true)]
public sealed class UserInteractionAuditFixCollection { }

[Collection("UserInteractionAuditFix")]
public sealed class UserInteractionAuditFixTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(null, true)]
    public async Task SeasonEpisodeFilter_GlobalNextUp_HonorsEnableResumable(bool? enableResumable, bool expectResumeReplacement)
    {
        using var f = new Fixture();
        var seriesId = Guid.NewGuid();
        var nextUpEpisodeId = Guid.NewGuid();
        var inProgressEpisode = new VisibleEpisode
        {
            Id = Guid.NewGuid(),
            Name = "In-Progress Ep",
            SeriesId = seriesId,
            ParentIndexNumber = 1,
            IndexNumber = 2
        };

        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemList")
            {
                var query = Assert.IsType<InternalItemsQuery>(args![0]);
                return query.IsResumable == true
                    ? new List<BaseItem> { inProgressEpisode }
                    : new List<BaseItem>();
            }

            return null;
        });
        var userData = Proxy<IUserDataManager>.Create((_, _) => new UserItemData { Key = "k", LastPlayedDate = DateTime.UtcNow });
        var dtoService = Proxy<IDtoService>.Create((method, args) =>
            method.Name == "GetBaseItemDto"
                ? new BaseItemDto { Id = ((BaseItem)args![0]!).Id, Name = ((BaseItem)args[0]!).Name, SeriesId = seriesId }
                : null);

        var resolver = new SeriesResumeResolver(library, userData);
        var filter = new SeasonEpisodeFilter(
            f.Cache, library, f.Users, dtoService, null!, resolver, f.Guard(library),
            NullLogger<SeasonEpisodeFilter>.Instance);

        var args = new Dictionary<string, object?> { ["userId"] = f.User.Id };
        if (enableResumable.HasValue)
        {
            args["enableResumable"] = enableResumable.Value;
        }

        var ctx = f.Context("TvShows", "GetNextUp", args);
        var nextUpPayload = new QueryResult<BaseItemDto>(
            [new BaseItemDto { Id = nextUpEpisodeId, Name = "Unwatched Next Up", SeriesId = seriesId }]);

        await filter.OnActionExecutionAsync(ctx, () =>
            Task.FromResult(new ActionExecutedContext(ctx, [], new object()) { Result = new OkObjectResult(nextUpPayload) }));

        var returned = Assert.Single(nextUpPayload.Items);
        Assert.Equal(expectResumeReplacement ? inProgressEpisode.Id : nextUpEpisodeId, returned.Id);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SeasonEpisodeFilter_SeriesNextUp_HonorsEnableResumable(bool enableResumable, bool expectShortCircuit)
    {
        using var f = new Fixture();
        var nativeSeries = new VisibleSeries { Id = Guid.NewGuid(), Name = "Show" };
        var inProgressEpisode = new VisibleEpisode
        {
            Id = Guid.NewGuid(),
            Name = "In-Progress Ep",
            SeriesId = nativeSeries.Id,
            ParentIndexNumber = 1,
            IndexNumber = 2
        };

        var library = Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemById" when (Guid)args![0]! == nativeSeries.Id => nativeSeries,
            "GetItemList" => Assert.IsType<InternalItemsQuery>(args![0]).IsResumable == true
                ? new List<BaseItem> { inProgressEpisode }
                : new List<BaseItem>(),
            _ => null
        });
        var userData = Proxy<IUserDataManager>.Create((_, _) => new UserItemData { Key = "k", LastPlayedDate = DateTime.UtcNow });
        var dtoService = Proxy<IDtoService>.Create((method, args) =>
            method.Name == "GetBaseItemDto"
                ? new BaseItemDto { Id = ((BaseItem)args![0]!).Id, Name = ((BaseItem)args[0]!).Name, SeriesId = nativeSeries.Id }
                : null);

        var resolver = new SeriesResumeResolver(library, userData);
        var filter = new SeasonEpisodeFilter(
            f.Cache, library, f.Users, dtoService, null!, resolver, f.Guard(library),
            NullLogger<SeasonEpisodeFilter>.Instance);

        var ctx = f.Context("TvShows", "GetNextUp", new()
        {
            ["seriesId"] = nativeSeries.Id,
            ["userId"] = f.User.Id,
            ["enableResumable"] = enableResumable
        });

        bool nextCalled = false;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(ctx, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>(Array.Empty<BaseItemDto>()))
            });
        });

        Assert.Equal(!expectShortCircuit, nextCalled);
        if (expectShortCircuit)
        {
            var result = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(ctx.Result).Value);
            Assert.Equal(inProgressEpisode.Id, Assert.Single(result.Items).Id);
        }
    }

    [Theory]
    [InlineData("isFavorite")]
    [InlineData("isPlayed")]
    [InlineData("filter-favorite")]
    [InlineData("filter-played")]
    [InlineData("filter-resumable")]
    public async Task SearchActionFilter_BypassesVirtualSearchOnPersonalOnlyFilters(string mode)
    {
        using var f = new Fixture();
        int searchCalls = 0;
        var tmdb = Proxy<ITmdbClient>.Create((method, _) =>
        {
            if (method.Name == "get_IsConfigured") return true;
            searchCalls++;
            throw new Exception("Virtual catalog search must not run for personal-only filters.");
        });
        var tvdb = Proxy<ITvdbClient>.Create((method, _) => method.Name == "get_IsConfigured" ? false : null);
        var library = Proxy<ILibraryManager>.Create((_, _) => new List<BaseItem>());
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "server");
        var factory = new SearchResultFactory(tmdb, tvdb, null!, null!, f.Cache, host, library, NullLogger<SearchResultFactory>.Instance);
        var direct = new DirectCatalogProvider(tmdb, tvdb, NullLogger<DirectCatalogProvider>.Instance);
        var stremio = new StremioCatalogProvider(null!, f.Memory, NullLogger<StremioCatalogProvider>.Instance);
        var mediarow = new MediarowService(null!, direct, stremio, factory, library, f.Memory, NullLogger<MediarowService>.Instance);
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var filter = new SearchActionFilter(mediarow, tracker, f.Guard(library), NullLogger<SearchActionFilter>.Instance);

        var args = new Dictionary<string, object?>
        {
            ["searchTerm"] = "Matrix",
            ["userId"] = f.User.Id,
            ["startIndex"] = 5,
            ["limit"] = 10
        };
        if (mode == "isFavorite") args["isFavorite"] = true;
        else if (mode == "isPlayed") args["isPlayed"] = true;
        else if (mode == "filter-favorite") args["filters"] = new[] { ItemFilter.IsFavorite };
        else if (mode == "filter-played") args["filters"] = new[] { ItemFilter.IsPlayed };
        else if (mode == "filter-resumable") args["filters"] = new[] { ItemFilter.IsResumable };

        var ctx = f.Context("Items", "GetItems", args);
        bool nextCalled = false;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(ctx, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>(Array.Empty<BaseItemDto>()))
            });
        });

        Assert.True(nextCalled);
        Assert.Equal(0, searchCalls);
        // Pagination arguments must remain untouched when bypassed.
        Assert.Equal(5, args["startIndex"]);
        Assert.Equal(10, args["limit"]);
    }

    [Fact]
    public async Task SearchActionFilter_FiltersDynamicResultsByYearsAndGenres()
    {
        using var f = new Fixture();
        f.User.MaxParentalRatingScore = null;
        f.Config.CatalogProvider = CatalogProvider.StremioAddon;
        f.Config.StremioCatalogUrl = "https://stremio.test";

        using var handler = new StubHttpHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            string json = path.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase)
                ? """{"id":"test","name":"Test","catalogs":[{"type":"movie","id":"top","extra":[{"name":"search"}]}]}"""
                : """{"metas":[{"id":"tt0133093","type":"movie","name":"Matrix 1999","releaseInfo":"1999","genres":["Action","Sci-Fi"]},{"id":"tt10838180","type":"movie","name":"Matrix 2021","releaseInfo":"2021","genres":["Action","Sci-Fi"]},{"id":"tt0163651","type":"movie","name":"Comedy 1999","releaseInfo":"1999","genres":["Comedy"]}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        var httpFactory = Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(handler, disposeHandler: false));
        var library = Proxy<ILibraryManager>.Create((method, _) => method.Name == "GetItemList" ? new List<BaseItem>() : null);
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "server");
        var factory = new SearchResultFactory(null!, null!, null!, null!, f.Cache, host, library, NullLogger<SearchResultFactory>.Instance);
        var direct = new DirectCatalogProvider(null!, null!, NullLogger<DirectCatalogProvider>.Instance);
        var stremio = new StremioCatalogProvider(httpFactory, f.Memory, NullLogger<StremioCatalogProvider>.Instance);
        var mediarow = new MediarowService(null!, direct, stremio, factory, library, f.Memory, NullLogger<MediarowService>.Instance);
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var filter = new SearchActionFilter(mediarow, tracker, f.Guard(library), NullLogger<SearchActionFilter>.Instance);

        var ctx = f.Context("Items", "GetItems", new()
        {
            ["searchTerm"] = "Matrix",
            ["userId"] = f.User.Id,
            ["includeItemTypes"] = new[] { BaseItemKind.Movie },
            ["years"] = new[] { 1999 },
            ["genres"] = new[] { "action" }
        });

        ActionExecutedContext? executed = null;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            executed = new ActionExecutedContext(ctx, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>(Array.Empty<BaseItemDto>()))
            };
            return Task.FromResult(executed);
        });

        var ok = Assert.IsType<OkObjectResult>(executed?.Result);
        var payload = Assert.IsType<QueryResult<BaseItemDto>>(ok.Value);
        var match = Assert.Single(payload.Items);
        Assert.Equal("Matrix 1999", match.Name);
        Assert.Equal(1, payload.TotalRecordCount);
    }

    [Fact]
    public async Task SearchActionFilter_LimitZero_DeduplicatesOverlappingLibraryItemsAndPreservesCountOnlyLocalQuery()
    {
        using var f = new Fixture();
        f.User.MaxParentalRatingScore = null;
        f.Config.CatalogProvider = CatalogProvider.StremioAddon;
        f.Config.StremioCatalogUrl = "https://stremio.test";

        var localMatrix = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Id = Guid.NewGuid(),
            Name = "Matrix 1999",
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt0133093" }
        };

        using var handler = new StubHttpHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            string json = path.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase)
                ? """{"id":"test","name":"Test","catalogs":[{"type":"movie","id":"top","extra":[{"name":"search"}]}]}"""
                : """{"metas":[{"id":"tt0133093","type":"movie","name":"Matrix 1999","releaseInfo":"1999"},{"id":"tt0234215","type":"movie","name":"Matrix Reloaded","releaseInfo":"2003"}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        var httpFactory = Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(handler, disposeHandler: false));
        var library = Proxy<ILibraryManager>.Create((method, _) => method.Name == "GetItemList"
            ? new List<BaseItem> { localMatrix }
            : null);
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "server");
        var factory = new SearchResultFactory(null!, null!, null!, null!, f.Cache, host, library, NullLogger<SearchResultFactory>.Instance);
        var direct = new DirectCatalogProvider(null!, null!, NullLogger<DirectCatalogProvider>.Instance);
        var stremio = new StremioCatalogProvider(httpFactory, f.Memory, NullLogger<StremioCatalogProvider>.Instance);
        var mediarow = new MediarowService(null!, direct, stremio, factory, library, f.Memory, NullLogger<MediarowService>.Instance);
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var filter = new SearchActionFilter(mediarow, tracker, f.Guard(library), NullLogger<SearchActionFilter>.Instance);

        var args = new Dictionary<string, object?>
        {
            ["searchTerm"] = "Matrix",
            ["userId"] = f.User.Id,
            ["includeItemTypes"] = new[] { BaseItemKind.Movie },
            ["startIndex"] = 5,
            ["limit"] = 0
        };
        var ctx = f.Context("Items", "GetItems", args);

        int? forwardedLimit = null;
        ActionExecutedContext? executed = null;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            forwardedLimit = args["limit"] as int?;
            executed = new ActionExecutedContext(ctx, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>(0, 1, Array.Empty<BaseItemDto>()))
            };
            return Task.FromResult(executed);
        });

        Assert.Equal(0, forwardedLimit);
        var ok = Assert.IsType<OkObjectResult>(executed?.Result);
        var payload = Assert.IsType<QueryResult<BaseItemDto>>(ok.Value);
        Assert.Empty(payload.Items);
        Assert.Equal(5, payload.StartIndex);
        // 1 local (Matrix 1999) + 1 unseen dynamic (Matrix Reloaded); overlapping tt0133093 is not double-counted.
        Assert.Equal(2, payload.TotalRecordCount);
    }

    [Fact]
    public async Task SeasonEpisodeFilter_GetEpisodes_LimitZeroReturnsEmptyPageWithAccurateTotalCount()
    {
        using var f = new Fixture();
        f.User.MaxParentalRatingScore = null;
        var seriesId = Guid.NewGuid();
        var seriesDto = new BaseItemDto
        {
            Id = seriesId,
            Name = "Virtual Show",
            Type = BaseItemKind.Series,
            ProviderIds = new Dictionary<string, string> { ["Mediarow"] = "virtual", ["Imdb"] = "tt9999999" }
        };
        var episodes = new List<BaseItemDto>
        {
            new() { Id = Guid.NewGuid(), Name = "Ep 1", Type = BaseItemKind.Episode, SeriesId = seriesId, ParentIndexNumber = 1, IndexNumber = 1, ProviderIds = new Dictionary<string, string> { ["Mediarow"] = "virtual" } },
            new() { Id = Guid.NewGuid(), Name = "Ep 2", Type = BaseItemKind.Episode, SeriesId = seriesId, ParentIndexNumber = 1, IndexNumber = 2, ProviderIds = new Dictionary<string, string> { ["Mediarow"] = "virtual" } },
            new() { Id = Guid.NewGuid(), Name = "Ep 3", Type = BaseItemKind.Episode, SeriesId = seriesId, ParentIndexNumber = 1, IndexNumber = 3, ProviderIds = new Dictionary<string, string> { ["Mediarow"] = "virtual" } }
        };
        f.Cache.StoreItem(seriesDto);
        f.Cache.StoreEpisodesForSeries(seriesId, episodes);

        var library = Proxy<ILibraryManager>.Create((method, _) => method.Name switch
        {
            "GetItemById" => null,
            "GetItemList" => new List<BaseItem>(),
            "GetItemsResult" => new QueryResult<BaseItem>(Array.Empty<BaseItem>()),
            _ => null
        });
        var persistence = new PersistenceService(library, f.Cache, NullLogger<PersistenceService>.Instance);
        var filter = new SeasonEpisodeFilter(
            f.Cache, library, f.Users, null!, persistence, null!, f.Guard(library),
            NullLogger<SeasonEpisodeFilter>.Instance);

        var ctx = f.Context("TvShows", "GetEpisodes", new()
        {
            ["seriesId"] = seriesId,
            ["season"] = 1,
            ["userId"] = f.User.Id,
            ["startIndex"] = 0,
            ["limit"] = 0
        });

        await filter.OnActionExecutionAsync(ctx, () => throw new Exception("Virtual series episodes should be served directly."));

        var ok = Assert.IsType<OkObjectResult>(ctx.Result);
        var payload = Assert.IsType<QueryResult<BaseItemDto>>(ok.Value);
        Assert.Empty(payload.Items);
        Assert.Equal(0, payload.StartIndex);
        Assert.Equal(3, payload.TotalRecordCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MediarowHomeController_GetSections_ExposesHomeRowsEnabledFlag(bool enableHomeRows)
    {
        using var f = new Fixture();
        f.Config.EnableHomeRows = enableHomeRows;
        var library = Proxy<ILibraryManager>.Create((_, _) => null);
        var prefStore = new UserPreferenceStore(f.Root, NullLogger<UserPreferenceStore>.Instance);
        var prefFilter = new UserPreferenceFilter(prefStore, new EmptyWatchedLookup());
        var manager = new HomeSectionManager(f.Memory, NullLogger<HomeSectionManager>.Instance, prefStore);
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var bootstrapper = new HomeSectionBootstrapper(manager, null!, f.Cache, tracker, NullLogger<HomeSectionBootstrapper>.Instance);
        var controller = new MediarowHomeController(
            manager, prefStore, prefFilter, bootstrapper, f.Guard(library), f.Cache, tracker, null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = f.Principal }
            }
        };

        var result = controller.GetSections(f.User.Id);
        Assert.NotNull(result.Value);
        Assert.Equal(enableHomeRows, result.Value!.HomeRowsEnabled);
        if (!enableHomeRows)
        {
            Assert.Empty(result.Value.Items);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class EmptyWatchedLookup : IWatchedTitleLookup
    {
        public IReadOnlySet<Guid> GetWatchedItemIds(Guid userId, IReadOnlyList<BaseItemDto> items) => new HashSet<Guid>();
    }

    private sealed class VisibleSeries : Series
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class VisibleEpisode : Episode
    {
        public override LocationType LocationType => LocationType.FileSystem;
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class TestPlugin(IApplicationPaths paths, IXmlSerializer serializer, PluginConfiguration config)
        : MediarowPlugin(paths, serializer, NullLogger<MediarowPlugin>.Instance)
    {
        public void SetConfig() => Configuration = config;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly MediarowPlugin? _original = MediarowPlugin.Instance;
        public readonly string Root = Path.Combine(Path.GetTempPath(), "mediarow-ux-audit-" + Guid.NewGuid().ToString("N"));
        public readonly MemoryCache Memory = new(new MemoryCacheOptions());
        public readonly User User = new("viewer", "test", "test") { Id = Guid.NewGuid(), MaxParentalRatingScore = 13 };
        public readonly PluginConfiguration Config = new()
        {
            Enabled = true,
            CatalogProvider = CatalogProvider.Direct,
            TmdbApiKey = "test-key",
            EnableHomeRows = true,
            HomeRowContentCategories = ["Movies", "Series"]
        };
        public readonly IApplicationPaths Paths;
        public readonly IUserManager Users;
        public readonly DynamicItemCache Cache;
        public ClaimsPrincipal Principal => new(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, User.Id.ToString())], "test"));

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Paths = Proxy<IApplicationPaths>.Create((_, _) => Root);
            new TestPlugin(Paths, Proxy<IXmlSerializer>.Create((_, _) => null), Config).SetConfig();
            User.SetPermission(PermissionKind.EnableAllFolders, true);
            Users = Proxy<IUserManager>.Create((_, _) => User);
            Cache = new(Memory, NullLogger<DynamicItemCache>.Instance);
        }

        public UserPermissionGuard Guard(ILibraryManager library) => new(
            Users,
            library,
            Proxy<ILocalizationManager>.Create((_, _) => new ParentalRatingScore(10, null)),
            Cache,
            Memory);

        public ActionExecutingContext Context(string controller, string action, Dictionary<string, object?> args) => new(
            new ActionContext(
                new DefaultHttpContext { User = Principal },
                new RouteData(),
                new ControllerActionDescriptor { ControllerName = controller, ActionName = action }),
            [],
            args,
            new object());

        public void Dispose()
        {
            typeof(MediarowPlugin).GetProperty(nameof(MediarowPlugin.Instance))!.SetValue(null, _original);
            Memory.Dispose();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    public class Proxy<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[]?, object?> _invoke = null!;
        public static T Create(Func<MethodInfo, object?[]?, object?> invoke)
        {
            var value = Create<T, Proxy<T>>();
            ((Proxy<T>)(object)value)._invoke = invoke;
            return value;
        }
        protected override object? Invoke(MethodInfo? method, object?[]? args) => _invoke(method!, args);
    }
}
