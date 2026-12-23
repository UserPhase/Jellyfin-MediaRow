using System.Net;
using System.Text;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.ScheduledTasks;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class SyncSkipSegmentsTaskTests
{
    private static readonly long Runtime = TimeSpan.FromMinutes(24).Ticks;

    [Fact]
    public void TaskMetadataAndDefault24HourTriggerFollowMediarowConventions()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var task = new SyncSkipSegmentsTask(
            AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((_, _) => null),
            new SkipSegmentService(null!, cache, null, NullLogger<SkipSegmentService>.Instance),
            NullLogger<SyncSkipSegmentsTask>.Instance);

        Assert.Equal("Mediarow: Sync Skip Segments", task.Name);
        Assert.Equal("MediarowSkipSegmentsSync", task.Key);
        Assert.Equal("Mediarow", task.Category);
        Assert.False(string.IsNullOrWhiteSpace(task.Description));

        var trigger = Assert.Single(task.GetDefaultTriggers());
        Assert.Equal(TaskTriggerInfoType.IntervalTrigger, trigger.Type);
        Assert.Equal(TimeSpan.FromHours(24).Ticks, trigger.IntervalTicks);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DisabledOrOptedOutConfigurationIsANoOp(bool pluginEnabled, bool onlineSkipEnabled)
    {
        var libraryCalls = 0;
        var httpCalls = 0;
        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, _) =>
        {
            libraryCalls++;
            return new QueryResult<BaseItem>([]);
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = CreateService(_ =>
        {
            httpCalls++;
            return Task.FromResult(JsonOk("""{"intro":[{"start_ms":10000,"end_ms":40000}]}"""));
        }, cache);

        var task = new SyncSkipSegmentsTask(library, service, NullLogger<SyncSkipSegmentsTask>.Instance)
        {
            Config = new PluginConfiguration { Enabled = pluginEnabled, EnableOnlineSkipSegments = onlineSkipEnabled },
            RequestDelay = TimeSpan.Zero
        };

        var reported = new List<double>();
        await task.ExecuteAsync(new RecordingProgress(reported), CancellationToken.None);

        Assert.Equal(0, libraryCalls);
        Assert.Equal(0, httpCalls);
        Assert.Contains(100d, reported);
    }

    [Fact]
    public async Task SkipsIneligibleEpisodesAndLocalIntroSkipperEpisodesAndWarmsRemainingIntoCache()
    {
        var eligibleSeries = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "42" } };
        var noIdSeries = new Series { Id = Guid.NewGuid(), ProviderIds = new() };
        var aniListOnlySeries = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["AniList"] = "12345" } };

        var epEligible = new Episode { Id = Guid.NewGuid(), SeriesId = eligibleSeries.Id, ParentIndexNumber = 1, IndexNumber = 1, RunTimeTicks = Runtime };
        var epPartialLocal = new Episode { Id = Guid.NewGuid(), SeriesId = eligibleSeries.Id, ParentIndexNumber = 1, IndexNumber = 2, RunTimeTicks = Runtime };
        var epHasCoreLocal = new Episode { Id = Guid.NewGuid(), SeriesId = eligibleSeries.Id, ParentIndexNumber = 1, IndexNumber = 3, RunTimeTicks = Runtime };
        var epNoSeason = new Episode { Id = Guid.NewGuid(), SeriesId = eligibleSeries.Id, ParentIndexNumber = null, IndexNumber = 4, RunTimeTicks = Runtime };
        var epNoNumber = new Episode { Id = Guid.NewGuid(), SeriesId = eligibleSeries.Id, ParentIndexNumber = 1, IndexNumber = null, RunTimeTicks = Runtime };
        var epNoIds = new Episode { Id = Guid.NewGuid(), SeriesId = noIdSeries.Id, ParentIndexNumber = 1, IndexNumber = 1, RunTimeTicks = Runtime };
        var epAniListS2 = new Episode { Id = Guid.NewGuid(), SeriesId = aniListOnlySeries.Id, ParentIndexNumber = 2, IndexNumber = 1, RunTimeTicks = Runtime };

        var allEpisodes = new BaseItem[] { epEligible, epPartialLocal, epHasCoreLocal, epNoSeason, epNoNumber, epNoIds, epAniListS2 };
        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemsResult" => new QueryResult<BaseItem>(allEpisodes),
            "GetItemById" => (Guid)args![0]! switch
            {
                var id when id == eligibleSeries.Id => eligibleSeries,
                var id when id == noIdSeries.Id => noIdSeries,
                var id when id == aniListOnlySeries.Id => aniListOnlySeries,
                _ => null
            },
            _ => null
        });

        var segmentManager = AioStreamsPlaybackTests.Proxy<IMediaSegmentManager>.Create((method, args) => method.Name switch
        {
            "HasSegments" => (Guid)args![0]! == epHasCoreLocal.Id || (Guid)args[0]! == epPartialLocal.Id,
            "GetSegmentsAsync" => ((BaseItem)args![0]!).Id == epHasCoreLocal.Id
                ? Task.FromResult<IEnumerable<MediaSegmentDto>>(
                [
                    new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = epHasCoreLocal.Id, Type = MediaSegmentType.Intro, StartTicks = 10, EndTicks = 20 },
                    new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = epHasCoreLocal.Id, Type = MediaSegmentType.Outro, StartTicks = 100, EndTicks = 200 }
                ])
                : Task.FromResult<IEnumerable<MediaSegmentDto>>(
                [
                    new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = epPartialLocal.Id, Type = MediaSegmentType.Intro, StartTicks = 10, EndTicks = 20 }
                ]),
            _ => null
        });

        var requestedUrls = new List<string>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = CreateService(req =>
        {
            lock (requestedUrls)
            {
                requestedUrls.Add(req.RequestUri!.ToString());
            }

            return Task.FromResult(JsonOk("""{"intro":[{"start_ms":10000,"end_ms":40000}],"credits":[{"start_ms":1200000,"end_ms":1260000}]}"""));
        }, cache);

        var task = new SyncSkipSegmentsTask(library, service, NullLogger<SyncSkipSegmentsTask>.Instance, segmentManager)
        {
            Config = new PluginConfiguration { Enabled = true, EnableOnlineSkipSegments = true },
            MaxConcurrency = 1,
            RequestDelay = TimeSpan.Zero
        };

        await task.ExecuteAsync(new RecordingProgress([]), CancellationToken.None);

        // Only epEligible (S1E1) and epPartialLocal (S1E2) should hit TheIntroDB.
        Assert.Equal(2, requestedUrls.Count);
        Assert.Contains(requestedUrls, url => url.Contains("tmdb_id=42&season=1&episode=1", StringComparison.Ordinal));
        Assert.Contains(requestedUrls, url => url.Contains("tmdb_id=42&season=1&episode=2", StringComparison.Ordinal));

        // Second run while cache is warm makes zero additional upstream calls.
        await task.ExecuteAsync(new RecordingProgress([]), CancellationToken.None);
        Assert.Equal(2, requestedUrls.Count);
    }

    [Fact]
    public async Task EnforcesBoundedConcurrencyAndHandlesCancellationCleanly()
    {
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "77" } };
        var episodes = Enumerable.Range(1, 8)
            .Select(ep => (BaseItem)new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = ep, RunTimeTicks = Runtime })
            .ToArray();

        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemsResult" => new QueryResult<BaseItem>(episodes),
            "GetItemById" => (Guid)args![0]! == series.Id ? series : null,
            _ => null
        });

        int active = 0;
        int peak = 0;
        int totalCalls = 0;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = CreateService(async (_, ct) =>
        {
            Interlocked.Increment(ref totalCalls);
            int now = Interlocked.Increment(ref active);
            int observed;
            while (now > (observed = Volatile.Read(ref peak)))
            {
                Interlocked.CompareExchange(ref peak, now, observed);
            }

            try
            {
                await Task.Delay(25, ct);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }

            return JsonOk("""{"intro":[{"start_ms":10000,"end_ms":40000}]}""");
        }, cache);

        var task = new SyncSkipSegmentsTask(library, service, NullLogger<SyncSkipSegmentsTask>.Instance)
        {
            Config = new PluginConfiguration { Enabled = true, EnableOnlineSkipSegments = true },
            MaxConcurrency = 2,
            RequestDelay = TimeSpan.Zero
        };

        await task.ExecuteAsync(new RecordingProgress([]), CancellationToken.None);
        Assert.Equal(8, totalCalls);
        Assert.InRange(peak, 1, 2);

        // Cancellation aborts cleanly without hammering remaining episodes or poisoning cache.
        var cancelCalls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelCache = new MemoryCache(new MemoryCacheOptions());
        var cancelService = CreateService(async (_, ct) =>
        {
            Interlocked.Increment(ref cancelCalls);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return JsonOk("{}");
        }, cancelCache);

        var cancelTask = new SyncSkipSegmentsTask(library, cancelService, NullLogger<SyncSkipSegmentsTask>.Instance)
        {
            Config = new PluginConfiguration { Enabled = true, EnableOnlineSkipSegments = true },
            MaxConcurrency = 1,
            RequestDelay = TimeSpan.Zero
        };

        using var cts = new CancellationTokenSource();
        var run = cancelTask.ExecuteAsync(new RecordingProgress([]), cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(1, cancelCalls);
        Assert.False(cancelService.IsCached(new SkipSegmentRequest(null, "77", null, null, 1, 1, Runtime)));
    }

    [Fact]
    public async Task StopsEarlyAndCleanlyOnSustained429RateLimits()
    {
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "88" } };
        var episodes = Enumerable.Range(1, 6)
            .Select(ep => (BaseItem)new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = ep, RunTimeTicks = Runtime })
            .ToArray();

        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemsResult" => new QueryResult<BaseItem>(episodes),
            "GetItemById" => (Guid)args![0]! == series.Id ? series : null,
            _ => null
        });

        int calls = 0;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = CreateService(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        }, cache);

        var task = new SyncSkipSegmentsTask(library, service, NullLogger<SyncSkipSegmentsTask>.Instance)
        {
            Config = new PluginConfiguration { Enabled = true, EnableOnlineSkipSegments = true },
            MaxConcurrency = 1,
            RequestDelay = TimeSpan.Zero,
            RateLimitBackoff = TimeSpan.Zero,
            MaxConsecutiveRateLimits = 2
        };

        var reported = new List<double>();
        await task.ExecuteAsync(new RecordingProgress(reported), CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Contains(100d, reported);
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static SkipSegmentService CreateService(Func<HttpRequestMessage, Task<HttpResponseMessage>> send, IMemoryCache cache) =>
        CreateService((req, _) => send(req), cache);

    private static SkipSegmentService CreateService(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, IMemoryCache cache) =>
        new(new StubFactory(new StubHandler(send)), cache, null, NullLogger<SkipSegmentService>.Instance);

    private sealed class RecordingProgress(List<double> values) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (values)
            {
                values.Add(value);
            }
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
