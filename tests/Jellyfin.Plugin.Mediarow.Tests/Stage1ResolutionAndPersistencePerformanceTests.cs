using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class Stage1ResolutionAndPersistencePerformanceTests
{
    [Fact]
    public async Task TmdbClient_GetSeriesByExternalId_CachesResultSkipsSeasonZeroAndBoundsConcurrency()
    {
        var prevPlugin = MediarowPlugin.Instance;
        var config = new PluginConfiguration { TmdbApiKey = "test-tmdb-key", CacheTtlMinutes = 60 };
        InstallPluginConfig(config);

        try
        {
            var requestedUrls = new ConcurrentBag<string>();
            var activeSeasonCalls = 0;
            var maxActiveSeasonCalls = 0;

            using var handler = new StubHandler(async request =>
            {
                var url = request.RequestUri!.ToString();
                requestedUrls.Add(url);

                if (url.Contains("/find/", StringComparison.Ordinal))
                {
                    return JsonOk("""{"tv_results":[{"id":555,"name":"Long Show"}]}""");
                }

                if (url.Contains("/tv/555?", StringComparison.Ordinal))
                {
                    // Include Season 0 (Specials) + 12 regular seasons.
                    var seasons = string.Join(",", Enumerable.Range(0, 13).Select(n =>
                        $$"""{"id":{{1000 + n}},"season_number":{{n}},"name":"Season {{n}}"}"""));
                    return JsonOk($$"""{"id":555,"name":"Long Show","seasons":[{{seasons}}]}""");
                }

                if (url.Contains("/tv/555/season/", StringComparison.Ordinal))
                {
                    var current = Interlocked.Increment(ref activeSeasonCalls);
                    int observed;
                    do
                    {
                        observed = Volatile.Read(ref maxActiveSeasonCalls);
                    } while (current > observed && Interlocked.CompareExchange(ref maxActiveSeasonCalls, current, observed) != observed);

                    await Task.Delay(25).ConfigureAwait(false);
                    Interlocked.Decrement(ref activeSeasonCalls);
                    return JsonOk("""{"episodes":[{"id":1,"episode_number":1,"season_number":1,"name":"Ep 1"}]}""");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var cache = new MemoryCache(new MemoryCacheOptions());
            var client = new TmdbClient(new StubClientFactory(handler), cache, NullLogger<TmdbClient>.Instance);

            var first = await client.GetSeriesByExternalIdAsync("tt9999999");
            Assert.NotNull(first);
            Assert.DoesNotContain(requestedUrls, url => url.Contains("/season/0?", StringComparison.Ordinal));
            Assert.True(maxActiveSeasonCalls <= 6, $"Expected <=6 concurrent TMDB season requests, observed {maxActiveSeasonCalls}");
            var firstCallCount = requestedUrls.Count;

            // Second call must hit IMemoryCache with zero additional HTTP calls.
            var second = await client.GetSeriesByExternalIdAsync("tt9999999");
            Assert.Same(first, second);
            Assert.Equal(firstCallCount, requestedUrls.Count);
        }
        finally
        {
            if (prevPlugin != null)
            {
                InstallPluginConfig(prevPlugin.Configuration);
            }
        }
    }

    [Fact]
    public void PersistenceService_FindExistingLibraryItem_UsesPathFirstAndSingleProviderQuery()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "mediarow-stage1-find-" + Guid.NewGuid().ToString("N"));
        var moviesRoot = Path.Combine(tempRoot, "movies");
        var getItemsCalls = 0;
        var findByPathCalls = 0;
        InternalItemsQuery? capturedQuery = null;

        var nativeMovie = new Movie { Id = Guid.NewGuid(), Name = "Existing Movie" };
        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "FindByPath")
            {
                findByPathCalls++;
                return null;
            }

            if (method.Name == "GetItemsResult")
            {
                getItemsCalls++;
                capturedQuery = (InternalItemsQuery)args![0]!;
                return new QueryResult<BaseItem>([nativeMovie]);
            }

            throw new NotSupportedException(method.Name);
        });

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var persistence = new TestPersistence(library, cache, new PluginConfiguration { MoviesLibraryPath = moviesRoot });

        var dto = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Movie,
            Name = "Existing Movie",
            ProductionYear = 2024,
            ProviderIds = new Dictionary<string, string>
            {
                ["Imdb"] = "tt1111111",
                ["Tmdb"] = "222222",
                ["Tvdb"] = "333333"
            }
        };

        var found = persistence.FindExistingLibraryItem(dto);
        Assert.Same(nativeMovie, found);
        Assert.Equal(1, findByPathCalls);
        Assert.Equal(1, getItemsCalls);
        Assert.NotNull(capturedQuery);
        Assert.Equal(1, capturedQuery!.Limit);
        Assert.Equal("tt1111111", capturedQuery.HasAnyProviderId!["Imdb"]);
        Assert.Equal("222222", capturedQuery.HasAnyProviderId["Tmdb"]);
        Assert.Equal("333333", capturedQuery.HasAnyProviderId["Tvdb"]);
    }

    [Fact]
    public void PersistenceService_FindOwningLibraryFolder_WalksUpToAncestorLibraryRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "mediarow-stage1-root-" + Guid.NewGuid().ToString("N"));
        var moviesSubfolder = Path.Combine(root, "movies");
        var movieFolder = Path.Combine(moviesSubfolder, "Film (2024) [imdbid-tt1234]");
        var ancestorFolder = new Folder { Id = Guid.NewGuid(), Path = root };

        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "FindByPath")
            {
                var requested = (string)args![0]!;
                return string.Equals(requested, root, StringComparison.OrdinalIgnoreCase) ? ancestorFolder : null;
            }

            throw new NotSupportedException(method.Name);
        });

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var persistence = new TestPersistence(library, cache, new PluginConfiguration { MoviesLibraryPath = moviesSubfolder });

        var owner = persistence.FindOwningLibraryFolder(movieFolder);
        Assert.Same(ancestorFolder, owner);
    }

    [Fact]
    public void PlaybackItemResolver_BuildTitleKey_CanonicalizesAcrossVirtualDtos()
    {
        var first = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Series,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "TT0944947" }
        };
        var second = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Series,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt0944947" }
        };
        var movie = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Movie,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt0944947" }
        };

        Assert.Equal(PlaybackItemResolver.BuildTitleKey(first), PlaybackItemResolver.BuildTitleKey(second));
        Assert.NotEqual(PlaybackItemResolver.BuildTitleKey(first), PlaybackItemResolver.BuildTitleKey(movie));
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static void InstallPluginConfig(PluginConfiguration config)
    {
        var plugin = (MediarowPlugin)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MediarowPlugin));
        typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>)
            .GetProperty("Configuration")!
            .SetValue(plugin, config);
        typeof(MediarowPlugin)
            .GetProperty("Instance")!
            .SetValue(null, plugin);
    }

    private sealed class TestPersistence(ILibraryManager library, DynamicItemCache cache, PluginConfiguration config)
        : PersistenceService(library, cache, NullLogger<PersistenceService>.Instance)
    {
        protected override PluginConfiguration Config => config;
    }

    private sealed class StubClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
