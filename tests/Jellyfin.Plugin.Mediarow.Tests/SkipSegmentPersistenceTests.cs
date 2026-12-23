using System.Net;
using System.Text;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class SkipSegmentPersistenceTests
{
    private static readonly long Runtime = TimeSpan.FromMinutes(24).Ticks;
    private static readonly PluginConfiguration Enabled = new() { Enabled = true, EnableOnlineSkipSegments = true };

    [Fact]
    public void ProviderIdMatchesJellyfinDerivationForProviderName()
    {
        Assert.Equal("Mediarow", MediarowSegmentStore.ProviderName);
        Assert.Equal("mediarow".GetMD5().ToString("N"), MediarowSegmentStore.ProviderId);
        var itemId = Guid.NewGuid();
        Assert.True(MediarowSegmentStore.IsOwnSegment(MediarowSegmentStore.ToDto(itemId, new SkipSegment(MediaSegmentType.Intro, 1, 2))));
        Assert.False(MediarowSegmentStore.IsOwnSegment(new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = itemId, Type = MediaSegmentType.Intro }));
    }

    [Fact]
    public async Task StorePersistsOwnRowsSkipsForeignTypesAndNeverOverwritesOtherProviders()
    {
        var (episode, library) = Library();
        var db = new FakeSegmentDb();
        var foreignIntro = new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = episode.Id, Type = MediaSegmentType.Intro, StartTicks = 5, EndTicks = 50 };
        db.Rows.Add((foreignIntro, "introskipper"));
        var store = new MediarowSegmentStore(library, NullLogger<MediarowSegmentStore>.Instance, db.Manager);

        var online = new[]
        {
            new SkipSegment(MediaSegmentType.Intro, 100, 400),
            new SkipSegment(MediaSegmentType.Outro, 1000, 2000),
            new SkipSegment(MediaSegmentType.Preview, 2000, 2100)
        };
        Assert.True(await store.PersistAsync(episode, online, CancellationToken.None));

        Assert.Contains(db.Rows, row => row.Segment.Id == foreignIntro.Id && row.Provider == "introskipper");
        var own = db.Rows.Where(row => row.Provider == MediarowSegmentStore.ProviderId).Select(row => row.Segment).ToList();
        Assert.Equal([MediaSegmentType.Outro, MediaSegmentType.Preview], own.Select(row => row.Type).OrderBy(type => type.ToString(), StringComparer.Ordinal).ToArray());
        Assert.All(own, row => Assert.True(MediarowSegmentStore.IsOwnSegment(row)));

        // Same data again: no writes. Empty data: never deletes.
        int writes = db.Writes;
        Assert.False(await store.PersistAsync(episode, online, CancellationToken.None));
        Assert.False(await store.PersistAsync(episode, [], CancellationToken.None));
        Assert.Equal(writes, db.Writes);

        // Changed data replaces only Mediarow's own rows.
        Assert.True(await store.PersistAsync(episode, [new SkipSegment(MediaSegmentType.Outro, 1100, 2000)], CancellationToken.None));
        var outro = Assert.Single(db.Rows, row => row.Provider == MediarowSegmentStore.ProviderId);
        Assert.Equal(1100, outro.Segment.StartTicks);
        Assert.Contains(db.Rows, row => row.Segment.Id == foreignIntro.Id);

        // If Intro Skipper later supplies Outro as well, Mediarow cleans up its now-shadowed Outro row without touching foreign rows.
        var foreignOutro = new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = episode.Id, Type = MediaSegmentType.Outro, StartTicks = 1200, EndTicks = 1900 };
        db.Rows.Add((foreignOutro, "introskipper"));
        Assert.True(await store.PersistAsync(episode, [new SkipSegment(MediaSegmentType.Outro, 1100, 2000)], CancellationToken.None));
        Assert.DoesNotContain(db.Rows, row => row.Provider == MediarowSegmentStore.ProviderId);
        Assert.Contains(db.Rows, row => row.Segment.Id == foreignIntro.Id);
        Assert.Contains(db.Rows, row => row.Segment.Id == foreignOutro.Id);
    }

    [Fact]
    public async Task StoreDoesNotPersistVirtualItemsOrLibrariesThatDisabledMediarow()
    {
        var (episode, library) = Library();
        var db = new FakeSegmentDb();
        var virtualEpisode = new Episode { Id = Guid.NewGuid(), IndexNumber = 1, ParentIndexNumber = 1 };
        var store = new MediarowSegmentStore(library, NullLogger<MediarowSegmentStore>.Instance, db.Manager);
        Assert.False(await store.PersistAsync(virtualEpisode, [new SkipSegment(MediaSegmentType.Intro, 1, 10)], CancellationToken.None));

        var disabledLibrary = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemById" => (Guid)args![0]! == episode.Id ? episode : null,
            "GetLibraryOptions" => new LibraryOptions { DisabledMediaSegmentProviders = ["Mediarow"] },
            _ => null
        });
        var disabledStore = new MediarowSegmentStore(disabledLibrary, NullLogger<MediarowSegmentStore>.Instance, db.Manager);
        Assert.False(await disabledStore.PersistAsync(episode, [new SkipSegment(MediaSegmentType.Intro, 1, 10)], CancellationToken.None));
        Assert.Empty(db.Rows);
    }

    [Fact]
    public async Task ProviderReusesExistingRowsAndLooksUpNewItemsWithDeterministicIds()
    {
        var (episode, library) = Library();
        int calls = 0;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = Service(_ =>
        {
            calls++;
            return Json("""{"intro":[{"start_ms":10000,"end_ms":40000}],"credits":[{"start_ms":1300000,"end_ms":null}]}""");
        }, cache);
        var provider = new MediarowSegmentProvider(library, service, NullLogger<MediarowSegmentProvider>.Instance) { Config = Enabled };

        Assert.Equal("Mediarow", provider.Name);
        Assert.True(await provider.Supports(episode));
        Assert.False(await new MediarowSegmentProvider(library, service, NullLogger<MediarowSegmentProvider>.Instance)
        {
            Config = new PluginConfiguration { Enabled = true, EnableOnlineSkipSegments = false }
        }.Supports(episode));

        var existing = MediarowSegmentStore.ToDto(episode.Id, new SkipSegment(MediaSegmentType.Intro, 1, 2));
        var kept = await provider.GetMediaSegments(new MediaSegmentGenerationRequest { ItemId = episode.Id, ExistingSegments = [existing] }, CancellationToken.None);
        Assert.Equal(existing.Id, Assert.Single(kept).Id);
        Assert.Equal(0, calls);

        var fresh = await provider.GetMediaSegments(new MediaSegmentGenerationRequest { ItemId = episode.Id, ExistingSegments = [] }, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Equal(2, fresh.Count);
        Assert.All(fresh, row => Assert.True(MediarowSegmentStore.IsOwnSegment(row)));
    }

    [Fact]
    public async Task MovieLookupsUseTheIntroDbAndPreviewWithoutEndRunsToRuntime()
    {
        var urls = new List<string>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = Service(request =>
        {
            urls.Add(request.RequestUri!.ToString());
            return Json("""{"credits":[{"start_ms":1300000,"end_ms":1380000}],"preview":[{"start_ms":1390000,"end_ms":null}]}""");
        }, cache);

        var movie = new Movie { Id = Guid.NewGuid(), RunTimeTicks = Runtime, ProviderIds = new() { ["Tmdb"] = "603" } };
        var request = SkipSegmentService.BuildRequest(movie);
        Assert.NotNull(request);
        Assert.True(request!.IsMovie);
        Assert.Null(SkipSegmentService.BuildRequest(new Movie { Id = Guid.NewGuid(), ProviderIds = new() { ["Imdb"] = "tt1" } }));

        var found = await service.GetSegmentsAsync(request, CancellationToken.None);
        Assert.Equal($"{SkipSegmentService.TheIntroDbUrl}?tmdb_id=603", Assert.Single(urls));
        var preview = Assert.Single(found, segment => segment.Type == MediaSegmentType.Preview);
        Assert.Equal(Runtime, preview.EndTicks);
        Assert.Contains(found, segment => segment.Type == MediaSegmentType.Outro);
    }

    [Fact]
    public async Task FilterServesPersistedRowsWithoutLookupDropsShadowedRowsAndPersistsColdMisses()
    {
        var (episode, library) = Library();
        int calls = 0;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = Service(_ =>
        {
            calls++;
            return Json("""{"intro":[{"start_ms":10000,"end_ms":40000}],"credits":[{"start_ms":1300000,"end_ms":1380000}]}""");
        }, cache);
        var db = new FakeSegmentDb();
        var store = new MediarowSegmentStore(library, NullLogger<MediarowSegmentStore>.Instance, db.Manager);
        var filter = new SkipSegmentFilter(library, service, new DynamicItemCache(cache, NullLogger<DynamicItemCache>.Instance), null, store) { Config = Enabled };

        // Persisted Mediarow Intro shadowed by Intro Skipper's Intro: ours is dropped, no outbound lookup.
        var foreignIntro = new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = episode.Id, Type = MediaSegmentType.Intro, StartTicks = 5, EndTicks = 50 };
        var ownIntro = MediarowSegmentStore.ToDto(episode.Id, new SkipSegment(MediaSegmentType.Intro, 100, 400));
        var ownOutro = MediarowSegmentStore.ToDto(episode.Id, new SkipSegment(MediaSegmentType.Outro, 1000, 2000));
        var served = await RunSegments(filter, episode.Id, [foreignIntro, ownIntro, ownOutro]);
        Assert.Equal([foreignIntro.Id, ownOutro.Id], served.Select(row => row.Id).ToArray());
        Assert.Equal(0, calls);

        // Cold miss: looked up once, returned immediately and persisted in the background.
        var cold = await RunSegments(filter, episode.Id, []);
        Assert.Equal(1, calls);
        Assert.Equal(2, cold.Count);
        await filter.PendingPersist!;
        Assert.Equal(2, db.Rows.Count(row => row.Provider == MediarowSegmentStore.ProviderId));
    }

    [Fact]
    public async Task AutoSyncQueuesNewItemsAfterQuietPeriodAndPersistsOnlyItemsWithoutMarkers()
    {
        var (episode, library) = Library();
        var series = (Series)library.GetItemById(episode.SeriesId)!;
        var covered = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 2, RunTimeTicks = Runtime };
        var items = new Dictionary<Guid, BaseItem> { [episode.Id] = episode, [covered.Id] = covered, [series.Id] = series };
        var lib = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemById" => items.GetValueOrDefault((Guid)args![0]!),
            _ => null
        });
        var db = new FakeSegmentDb();
        db.Rows.Add((MediarowSegmentStore.ToDto(covered.Id, new SkipSegment(MediaSegmentType.Intro, 1, 10)), MediarowSegmentStore.ProviderId));
        var urls = new List<string>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = Service(request =>
        {
            lock (urls)
            {
                urls.Add(request.RequestUri!.ToString());
            }

            return Json("""{"intro":[{"start_ms":10000,"end_ms":40000}]}""");
        }, cache);
        var store = new MediarowSegmentStore(lib, NullLogger<MediarowSegmentStore>.Instance, db.Manager);
        using var sync = new SkipSegmentAutoSyncService(lib, service, store, NullLogger<SkipSegmentAutoSyncService>.Instance)
        {
            Config = Enabled,
            QuietPeriod = TimeSpan.FromMilliseconds(50),
            RequestDelay = TimeSpan.Zero
        };

        Assert.False(sync.Enqueue(series));
        Assert.True(sync.Enqueue(episode));
        Assert.True(sync.Enqueue(covered));
        Assert.True(sync.Enqueue(episode));
        Assert.Equal(2, sync.PendingCount);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((sync.PendingCount > 0 || !sync.Running.IsCompleted || !db.Rows.Any(row => row.Segment.ItemId == episode.Id)) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Single(urls);
        Assert.Contains("episode=1", urls[0], StringComparison.Ordinal);
        Assert.Single(db.Rows, row => row.Segment.ItemId == episode.Id && row.Provider == MediarowSegmentStore.ProviderId);
        await sync.StopAsync(CancellationToken.None);
        Assert.False(sync.Enqueue(episode));
    }

    [Fact]
    public async Task ScheduledSyncPersistsMoviesAndEpisodesAndSkipsOwnStoredRowsOnRerun()
    {
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "42" } };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1, RunTimeTicks = Runtime };
        var movie = new Movie { Id = Guid.NewGuid(), RunTimeTicks = Runtime, ProviderIds = new() { ["Tmdb"] = "603" } };
        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemsResult" => new QueryResult<BaseItem>([episode, movie]),
            "GetItemById" => (Guid)args![0]! switch
            {
                var id when id == series.Id => series,
                var id when id == episode.Id => episode,
                var id when id == movie.Id => movie,
                _ => null
            },
            _ => null
        });

        var db = new FakeSegmentDb();
        var store = new MediarowSegmentStore(library, NullLogger<MediarowSegmentStore>.Instance, db.Manager);
        int calls = 0;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = Service(req =>
        {
            Interlocked.Increment(ref calls);
            return req.RequestUri!.ToString().Contains("tmdb_id=603", StringComparison.Ordinal)
                ? Json("""{"credits":[{"start_ms":1300000,"end_ms":1380000}]}""")
                : Json("""{"intro":[{"start_ms":10000,"end_ms":40000}],"preview":[{"start_ms":1390000,"end_ms":1410000}]}""");
        }, cache);

        var task = new Jellyfin.Plugin.Mediarow.ScheduledTasks.SyncSkipSegmentsTask(
            library, service, NullLogger<Jellyfin.Plugin.Mediarow.ScheduledTasks.SyncSkipSegmentsTask>.Instance, db.Manager, store)
        {
            Config = Enabled,
            MaxConcurrency = 1,
            RequestDelay = TimeSpan.Zero
        };

        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Contains(db.Rows, row => row.Segment.ItemId == movie.Id && row.Segment.Type == MediaSegmentType.Outro && row.Provider == MediarowSegmentStore.ProviderId);
        Assert.Contains(db.Rows, row => row.Segment.ItemId == episode.Id && row.Segment.Type == MediaSegmentType.Intro && row.Provider == MediarowSegmentStore.ProviderId);
        Assert.Contains(db.Rows, row => row.Segment.ItemId == episode.Id && row.Segment.Type == MediaSegmentType.Preview && row.Provider == MediarowSegmentStore.ProviderId);

        // Even after a simulated server restart (brand-new empty MemoryCache), persisted DB rows skip outbound calls.
        using var coldCache = new MemoryCache(new MemoryCacheOptions());
        var coldService = Service(_ =>
        {
            Interlocked.Increment(ref calls);
            return Json("{}");
        }, coldCache);
        var coldTask = new Jellyfin.Plugin.Mediarow.ScheduledTasks.SyncSkipSegmentsTask(
            library, coldService, NullLogger<Jellyfin.Plugin.Mediarow.ScheduledTasks.SyncSkipSegmentsTask>.Instance, db.Manager, store)
        {
            Config = Enabled,
            MaxConcurrency = 1,
            RequestDelay = TimeSpan.Zero
        };

        await coldTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task StoredOutroClampsToRuntimeAndAutoSyncReclampsOnceRuntimeArrives()
    {
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "99" } };
        // Initially unprobed (RunTimeTicks == null): Outro with null end stores start + 10m fallback.
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1, RunTimeTicks = null };
        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemById" => (Guid)args![0]! == series.Id ? series : (Guid)args[0]! == episode.Id ? episode : null,
            _ => null
        });

        var db = new FakeSegmentDb();
        var store = new MediarowSegmentStore(library, NullLogger<MediarowSegmentStore>.Instance, db.Manager);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = Service(_ => Json("""{"credits":[{"start_ms":1300000,"end_ms":null}]}"""), cache);
        using var sync = new SkipSegmentAutoSyncService(library, service, store, NullLogger<SkipSegmentAutoSyncService>.Instance)
        {
            Config = Enabled,
            RequestDelay = TimeSpan.Zero
        };

        // First pass while unprobed persists the initial marker.
        await sync.ProcessAsync([episode.Id], CancellationToken.None);
        var initialOutro = Assert.Single(db.Rows).Segment;
        Assert.Equal(MediaSegmentType.Outro, initialOutro.Type);
        Assert.True(initialOutro.EndTicks > Runtime);

        // Once Jellyfin probes RunTimeTicks (24m), NeedsRuntimeReclamp triggers and updates the persisted row to exact Runtime.
        episode.RunTimeTicks = Runtime;
        Assert.True(MediarowSegmentStore.NeedsRuntimeReclamp(episode, [initialOutro]));
        await sync.ProcessAsync([episode.Id], CancellationToken.None);

        var clampedOutro = Assert.Single(db.Rows).Segment;
        Assert.Equal(Runtime, clampedOutro.EndTicks);
        Assert.False(MediarowSegmentStore.NeedsRuntimeReclamp(episode, [clampedOutro]));
    }

    private static async Task<IReadOnlyList<MediaSegmentDto>> RunSegments(SkipSegmentFilter filter, Guid itemId, MediaSegmentDto[] rows)
    {
        var ctx = new ActionExecutingContext(
            new ActionContext(new DefaultHttpContext(), new RouteData(), new ControllerActionDescriptor { ControllerName = "MediaSegments", ActionName = "GetItemSegments" }),
            [],
            new Dictionary<string, object?> { ["itemId"] = itemId },
            new object());
        ActionExecutedContext? executed = null;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            executed = new ActionExecutedContext(ctx, [], new object()) { Result = new OkObjectResult(new QueryResult<MediaSegmentDto>(rows)) };
            return Task.FromResult(executed);
        });
        return Assert.IsType<QueryResult<MediaSegmentDto>>(Assert.IsType<OkObjectResult>(executed!.Result).Value).Items;
    }

    private static (Episode Episode, ILibraryManager Library) Library()
    {
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "42" } };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1, RunTimeTicks = Runtime };
        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemById" => (Guid)args![0]! == series.Id ? series : (Guid)args[0]! == episode.Id ? episode : null,
            _ => null
        });
        return (episode, library);
    }

    private static Task<HttpResponseMessage> Json(string json) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

    private static SkipSegmentService Service(Func<HttpRequestMessage, Task<HttpResponseMessage>> send, IMemoryCache cache) =>
        new(new StubFactory(new StubHandler(send)), cache, null, NullLogger<SkipSegmentService>.Instance);

    private sealed class FakeSegmentDb
    {
        public List<(MediaSegmentDto Segment, string Provider)> Rows { get; } = [];

        public int Writes { get; private set; }

        public IMediaSegmentManager Manager => AioStreamsPlaybackTests.Proxy<IMediaSegmentManager>.Create((method, args) =>
        {
            lock (Rows)
            {
                switch (method.Name)
                {
                    case "HasSegments":
                        return Rows.Any(row => row.Segment.ItemId == (Guid)args![0]!);
                    case "GetSegmentsAsync":
                        var item = (BaseItem)args![0]!;
                        return Task.FromResult<IEnumerable<MediaSegmentDto>>(Rows.Where(row => row.Segment.ItemId == item.Id).Select(row => row.Segment).ToList());
                    case "DeleteSegmentAsync":
                        Writes++;
                        Rows.RemoveAll(row => row.Segment.Id == (Guid)args![0]!);
                        return Task.CompletedTask;
                    case "CreateSegmentAsync":
                        Writes++;
                        var dto = (MediaSegmentDto)args![0]!;
                        Rows.Add((dto, (string)args[1]!));
                        return Task.FromResult(dto);
                    default:
                        return null;
                }
            }
        });
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
