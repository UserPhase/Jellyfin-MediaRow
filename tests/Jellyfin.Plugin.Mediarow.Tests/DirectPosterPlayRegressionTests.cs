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
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using Jellyfin.Plugin.Mediarow.Web;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

[CollectionDefinition("DirectPosterPlayRegression", DisableParallelization = true)]
public sealed class DirectPosterPlayRegressionCollection { }

[Collection("DirectPosterPlayRegression")]
public sealed class DirectPosterPlayRegressionTests
{
    [Fact]
    public async Task PlaybackItemResolver_WaitsForOwnedZeroEpisodeSeriesWithStrmFilesInsteadOfImmediateNull()
    {
        using var f = new Fixture();
        var source = f.Series();
        var series = new VisibleSeries { Id = Guid.NewGuid(), ProviderIds = source.ProviderIds! };
        int episodePolls = 0;
        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemsResult")
            {
                var query = Assert.IsType<InternalItemsQuery>(args![0]);
                if (query.IncludeItemTypes.Contains(BaseItemKind.Episode))
                {
                    episodePolls++;
                    return new QueryResult<BaseItem>(episodePolls >= 3
                        ? [new Episode { Id = Guid.NewGuid(), ParentIndexNumber = 1, IndexNumber = 1, Name = "Pilot" }]
                        : []);
                }

                return new QueryResult<BaseItem>([series]);
            }

            if (method.Name == "UpdateItemAsync") return Task.CompletedTask;
            if (method.Name == "FindByPath") return null;
            if (method.Name == "get_IsScanRunning") return false;
            if (method.Name == "QueueLibraryScan") return null;
            if (method.Name == "ValidateMediaLibrary") return Task.CompletedTask;
            throw new NotSupportedException(method.Name);
        });
        var persistence = new TestPersistence(library, f.Cache, f.Config);
        series.Path = persistence.GetSeriesFolderPath(source);
        Directory.CreateDirectory(Path.Combine(series.Path, "Season 01"));
        await File.WriteAllTextAsync(Path.Combine(series.Path, "Season 01", "Show S01E01.strm"), "mediarow://tv/tt7654321/1/1");

        var resolver = new PlaybackItemResolver(null!, persistence, library, f.Cache)
        {
            PollTimeout = TimeSpan.FromSeconds(5),
            PollInterval = TimeSpan.FromMilliseconds(20)
        };

        var resolved = await resolver.ResolveAsync(source, default);
        Assert.Same(series, resolved);
        Assert.True(episodePolls >= 3);
    }

    [Theory]
    [InlineData("TvShows", "GetNextUp", "seriesId")]
    [InlineData("TvShows", "GetEpisodes", "seriesId")]
    [InlineData("TvShows", "GetSeasons", "seriesId")]
    [InlineData("Items", "GetItems", "parentId")]
    public async Task SeasonEpisodeFilter_RedirectsPersistedVirtualSeriesOnAllColdRoutes(string controller, string action, string argName)
    {
        using var f = new Fixture();
        f.Config.StreamProvider = StreamProvider.AIOStreams;
        f.Config.EnablePersistence = true;
        var virtualSeries = f.Series();
        f.Cache.StoreItem(virtualSeries);
        var nativeSeries = new VisibleSeries { Id = Guid.NewGuid(), Path = Path.Combine(f.Root, "existing-show"), ProviderIds = virtualSeries.ProviderIds! };
        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemsResult")
            {
                var query = Assert.IsType<InternalItemsQuery>(args![0]);
                return query.IncludeItemTypes.Contains(BaseItemKind.Episode)
                    ? new QueryResult<BaseItem>([new Episode { Id = Guid.NewGuid(), ParentIndexNumber = 1, IndexNumber = 1 }])
                    : new QueryResult<BaseItem>([nativeSeries]);
            }

            if (method.Name == "GetItemById") return (Guid)args![0]! == nativeSeries.Id ? nativeSeries : null;
            return null;
        });
        var persistence = new TestPersistence(library, f.Cache, f.Config);
        var resolver = new PlaybackItemResolver(null!, persistence, library, f.Cache);
        var filter = new SeasonEpisodeFilter(
            f.Cache, library, f.Users, null!, persistence, null!, f.Guard(library),
            NullLogger<SeasonEpisodeFilter>.Instance, resolver);

        var ctx = f.Context(controller, action, new() { [argName] = virtualSeries.Id, ["userId"] = f.User.Id });
        bool nextCalled = false;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(ctx, [], new object()) { Result = new OkObjectResult(new QueryResult<BaseItemDto>()) });
        });

        Assert.True(nextCalled);
        Assert.Equal(nativeSeries.Id, ctx.ActionArguments[argName]);
    }

    [Fact]
    public async Task AioStreamsPlaybackFilter_ResolvesColdVirtualMovieAndRewritesItemId()
    {
        using var f = new Fixture();
        f.Config.StreamProvider = StreamProvider.AIOStreams;
        f.Config.EnablePersistence = true;
        f.Config.AIOStreamsUrl = "https://addon.test";
        var virtualMovie = f.Movie();
        f.Cache.StoreItem(virtualMovie);

        var strmPath = Path.Combine(f.Root, "movie.strm");
        await File.WriteAllTextAsync(strmPath, "mediarow://movie/tt1234567");
        var nativeMovie = new VisibleMovie { Id = Guid.NewGuid(), Path = strmPath, ProviderIds = virtualMovie.ProviderIds! };
        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemById") return (Guid)args![0]! == nativeMovie.Id ? nativeMovie : null;
            if (method.Name == "GetItemsResult") return new QueryResult<BaseItem>([nativeMovie]);
            return null;
        });

        var persistence = new TestPersistence(library, f.Cache, f.Config);
        var resolver = new PlaybackItemResolver(null!, persistence, library, f.Cache);
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");
        using var handler = new SingleStreamHandler();
        var httpFactory = Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(handler, disposeHandler: false));
        var client = new AIOStreamsClient(httpFactory, f.Memory, NullLogger<AIOStreamsClient>.Instance);
        var provider = new DynamicAioStreamsMediaSourceProvider(
            client, library, null!, f.Memory, NullLogger<DynamicAioStreamsMediaSourceProvider>.Instance,
            f.Cache, new AioStreamsHttpRelay(f.Memory, host));
        var filter = new AioStreamsPlaybackFilter(
            library, provider, NullLogger<AioStreamsPlaybackFilter>.Instance,
            f.Cache, resolver, f.Guard(library), f.Users);

        var ctx = f.Context("MediaInfo", "GetPostedPlaybackInfo", new() { ["itemId"] = virtualMovie.Id, ["userId"] = f.User.Id });
        bool nextCalled = false;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(ctx, [], new object()) { Result = new OkObjectResult(new MediaBrowser.Model.MediaInfo.PlaybackInfoResponse()) });
        });

        Assert.True(nextCalled);
        Assert.Equal(nativeMovie.Id, ctx.ActionArguments["itemId"]);
        Assert.Equal(true, ctx.ActionArguments["autoOpenLiveStream"]);
    }

    [Fact]
    public async Task AioStreamsPlaybackFilter_Returns409WhenPersistenceDisabledForVirtualMovie()
    {
        using var f = new Fixture();
        f.Config.StreamProvider = StreamProvider.AIOStreams;
        f.Config.EnablePersistence = false;
        var virtualMovie = f.Movie();
        f.Cache.StoreItem(virtualMovie);
        var library = Proxy<ILibraryManager>.Create((_, _) => null);
        var filter = new AioStreamsPlaybackFilter(
            library, null!, NullLogger<AioStreamsPlaybackFilter>.Instance,
            f.Cache, null, f.Guard(library), f.Users);

        var ctx = f.Context("MediaInfo", "GetPostedPlaybackInfo", new() { ["itemId"] = virtualMovie.Id, ["userId"] = f.User.Id });
        await filter.OnActionExecutionAsync(ctx, () => throw new Exception("Should return explicit 409 instead of 404 fallthrough."));

        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(409, result.StatusCode);
    }

    [Fact]
    public void SearchResultFactory_MarksBrowseOnlyAioStreamsMoviesAsVirtualNotPlayable()
    {
        using var f = new Fixture();
        f.Config.StreamProvider = StreamProvider.AIOStreams;
        f.Config.EnablePersistence = false;
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "server");
        var library = Proxy<ILibraryManager>.Create((_, _) => null);
        var factory = new SearchResultFactory(null!, null!, null!, null!, f.Cache, host, library, NullLogger<SearchResultFactory>.Instance);

        var dto = factory.CreateDtoFromCatalogItem(new CatalogItem
        {
            Id = "tt1234567",
            ImdbId = "tt1234567",
            Name = "Browse Only Movie",
            Type = CatalogContentType.Movie,
            ReleaseDate = DateTime.UtcNow.AddYears(-1)
        });

        Assert.Equal(LocationType.Virtual, dto.LocationType);
        Assert.Equal(default, dto.MediaType);
    }

    [Fact]
    public async Task ItemLookupFilter_SubstitutesResolvedNativeIdsForExplicitIdsQuery()
    {
        using var f = new Fixture();
        f.Config.StreamProvider = StreamProvider.AIOStreams;
        f.Config.EnablePersistence = true;
        f.Config.AIOStreamsUrl = "https://addon.test";
        var virtualMovie = f.Movie();
        f.Cache.StoreItem(virtualMovie);

        var strmPath = Path.Combine(f.Root, "batch.strm");
        await File.WriteAllTextAsync(strmPath, "mediarow://movie/tt1234567");
        var nativeMovie = new VisibleMovie { Id = Guid.NewGuid(), Path = strmPath, ProviderIds = virtualMovie.ProviderIds! };
        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemById") return (Guid)args![0]! == nativeMovie.Id ? nativeMovie : null;
            if (method.Name == "GetItemsResult") return new QueryResult<BaseItem>([nativeMovie]);
            return null;
        });

        var persistence = new TestPersistence(library, f.Cache, f.Config);
        var resolver = new PlaybackItemResolver(null!, persistence, library, f.Cache);
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");
        using var handler = new SingleStreamHandler();
        var httpFactory = Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(handler, disposeHandler: false));
        var client = new AIOStreamsClient(httpFactory, f.Memory, NullLogger<AIOStreamsClient>.Instance);
        var provider = new DynamicAioStreamsMediaSourceProvider(
            client, library, null!, f.Memory, NullLogger<DynamicAioStreamsMediaSourceProvider>.Instance,
            f.Cache, new AioStreamsHttpRelay(f.Memory, host));
        var filter = new ItemLookupFilter(
            f.Cache, null!, null!, persistence, host, library, null!, f.Users, null!,
            NullLogger<ItemLookupFilter>.Instance, provider, resolver, f.Guard(library), null!);

        var ctx = f.Context("Items", "GetItems", new() { ["ids"] = new[] { virtualMovie.Id }, ["userId"] = f.User.Id });
        bool nextCalled = false;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(ctx, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>([new BaseItemDto { Id = nativeMovie.Id, Name = "Movie" }]))
            });
        });

        Assert.True(nextCalled);
        var rewrittenIds = Assert.IsType<Guid[]>(ctx.ActionArguments["ids"]);
        Assert.Equal([nativeMovie.Id], rewrittenIds);
    }

    [Fact]
    public async Task WebIntegrationStartupFilter_SkipsInjectionWhenPluginDisabled()
    {
        using var f = new Fixture();
        f.Config.Enabled = false;
        using var services = new ServiceCollection().BuildServiceProvider();
        var builder = new ApplicationBuilder(services);
        new MediarowWebIntegrationStartupFilter().Configure(app =>
        {
            app.Run(context => context.Response.WriteAsync("<html><head></head><body>Home</body></html>"));
        })(builder);

        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/web/index.html";
        using var output = new MemoryStream();
        context.Response.Body = output;

        await builder.Build()(context);

        string html = Encoding.UTF8.GetString(output.ToArray());
        Assert.DoesNotContain("mediarow-home.js", html);
        Assert.DoesNotContain("mediarow-web=1", context.Response.Headers.SetCookie.ToString());
    }

    private sealed class SingleStreamHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"streams":[{"name":"1080p","url":"https://media.test/movie.mkv"}]}""", Encoding.UTF8, "application/json")
            });
    }

    private sealed class TestPersistence(ILibraryManager library, DynamicItemCache cache, PluginConfiguration config)
        : PersistenceService(library, cache, NullLogger<PersistenceService>.Instance)
    {
        protected override PluginConfiguration Config => config;
    }

    private sealed class VisibleSeries : Series
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class VisibleMovie : Movie
    {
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
        public readonly string Root = Path.Combine(Path.GetTempPath(), "mediarow-poster-play-" + Guid.NewGuid().ToString("N"));
        public readonly MemoryCache Memory = new(new MemoryCacheOptions());
        public readonly User User = new("caller", "test", "test") { Id = Guid.NewGuid(), MaxParentalRatingScore = 13 };
        public readonly PluginConfiguration Config = new()
        {
            Enabled = true,
            EnablePersistence = true,
            TriggerLibraryScan = true,
            StreamProvider = StreamProvider.AIOStreams,
            HomeRowContentCategories = ["Movies", "Series"]
        };
        public readonly IApplicationPaths Paths;
        public readonly IUserManager Users;
        public readonly DynamicItemCache Cache;
        public ClaimsPrincipal Principal => new(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, User.Id.ToString())], "test"));

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Config.PersistentLibraryPath = Root;
            Paths = Proxy<IApplicationPaths>.Create((_, _) => Root);
            new TestPlugin(Paths, Proxy<IXmlSerializer>.Create((_, _) => null), Config).SetConfig();
            User.SetPermission(PermissionKind.EnableAllFolders, true);
            Users = Proxy<IUserManager>.Create((_, _) => User);
            Cache = new(Memory, NullLogger<DynamicItemCache>.Instance);
        }

        public BaseItemDto Movie() => new()
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Movie,
            Name = "Direct Play Movie",
            OfficialRating = "PG",
            RunTimeTicks = 100,
            ProviderIds = new() { ["Mediarow"] = "movie:tt1234567", ["Imdb"] = "tt1234567" }
        };

        public BaseItemDto Series() => new()
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Series,
            Name = "Direct Play Show",
            OfficialRating = "PG",
            ProviderIds = new() { ["Mediarow"] = "series:tt7654321", ["Imdb"] = "tt7654321" }
        };

        public UserPermissionGuard Guard(ILibraryManager library) => new(Users, library,
            Proxy<ILocalizationManager>.Create((_, _) => new ParentalRatingScore(10, null)), Cache, Memory);

        public ActionExecutingContext Context(string controller, string action, Dictionary<string, object?> args) => new(
            new ActionContext(new DefaultHttpContext { User = Principal }, new RouteData(),
                new ControllerActionDescriptor { ControllerName = controller, ActionName = action }),
            [], args, new object());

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
