using System.Net;
using System.Text;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class SkipSegmentTests
{
    private static readonly long Runtime = TimeSpan.FromMinutes(42).Ticks;

    [Fact]
    public async Task MergesSourcesAndPrefersTheIntroDbPerType()
    {
        var urls = new List<string>();
        var service = Service(request =>
        {
            var url = request.RequestUri!.ToString();
            urls.Add(url);
            return url.StartsWith(SkipSegmentService.TheIntroDbUrl, StringComparison.Ordinal)
                ? """{"intro":[{"start_ms":60000,"end_ms":90000}],"credits":[]}"""
                : """{"intro":{"start_ms":1000,"end_ms":2000},"recap":{"start_ms":0,"end_ms":30000},"outro":{"start_ms":2400000,"end_ms":2450000}}""";
        });

        var result = await service.GetSegmentsAsync(new SkipSegmentRequest("tt1", "42", null, null, 2, 5, Runtime), CancellationToken.None);

        Assert.Equal(2, urls.Count);
        Assert.Contains(urls, url => url.Contains("tmdb_id=42&season=2&episode=5", StringComparison.Ordinal));
        Assert.Contains(urls, url => url.Contains("imdb_id=tt1&season=2&episode=5", StringComparison.Ordinal));
        Assert.Collection(
            result,
            recap => Assert.Equal(new SkipSegment(MediaSegmentType.Recap, 0, TimeSpan.FromSeconds(30).Ticks), recap),
            intro => Assert.Equal(new SkipSegment(MediaSegmentType.Intro, TimeSpan.FromSeconds(60).Ticks, TimeSpan.FromSeconds(90).Ticks), intro),
            outro => Assert.Equal(new SkipSegment(MediaSegmentType.Outro, TimeSpan.FromSeconds(2400).Ticks, TimeSpan.FromSeconds(2450).Ticks), outro));
    }

    [Fact]
    public async Task CreditsThatRunToTheEndExtendPastTheEndForTheNextEpisodePrompt()
    {
        var service = Service(_ => """{"credits":[{"start_ms":2460000,"end_ms":null}]}""");

        var result = await service.GetSegmentsAsync(new SkipSegmentRequest(null, "42", null, null, 1, 1, Runtime), CancellationToken.None);

        var outro = Assert.Single(result);
        Assert.Equal(MediaSegmentType.Outro, outro.Type);
        Assert.Equal(TimeSpan.FromSeconds(2460).Ticks, outro.StartTicks);
        Assert.True(outro.EndTicks > Runtime);
    }

    [Fact]
    public async Task AniSkipUsesTheReleaseClosestToTheEpisodeLength()
    {
        var urls = new List<string>();
        var service = Service(request =>
        {
            urls.Add(request.RequestUri!.ToString());
            return """
                {"found":true,"results":[
                  {"skipType":"op","interval":{"startTime":10,"endTime":100},"episodeLength":1300},
                  {"skipType":"op","interval":{"startTime":20,"endTime":110},"episodeLength":1420},
                  {"skipType":"ed","interval":{"startTime":1330,"endTime":1420},"episodeLength":1420}
                ]}
                """;
        });

        var result = await service.GetSegmentsAsync(
            new SkipSegmentRequest(null, null, null, "5114", 1, 3, TimeSpan.FromSeconds(1421).Ticks), CancellationToken.None);

        Assert.Equal($"{SkipSegmentService.AniSkipUrl}5114/3?types=op&types=ed&types=recap&episodeLength=0", Assert.Single(urls));
        Assert.Equal(new SkipSegment(MediaSegmentType.Intro, TimeSpan.FromSeconds(20).Ticks, TimeSpan.FromSeconds(110).Ticks), result[0]);
        Assert.Equal(MediaSegmentType.Outro, result[1].Type);
        Assert.True(result[1].EndTicks > TimeSpan.FromSeconds(1421).Ticks);
    }

    [Fact]
    public async Task FailedSourcesAndInvalidTimesAreIgnoredAndCached()
    {
        var calls = 0;
        var service = Service(request =>
        {
            calls++;
            if (request.RequestUri!.ToString().StartsWith(SkipSegmentService.IntroDbUrl, StringComparison.Ordinal))
            {
                throw new HttpRequestException("offline");
            }

            return """{"intro":[{"start_ms":90000,"end_ms":30000}],"recap":[{"start_ms":3000000,"end_ms":3100000}]}""";
        });
        var request = new SkipSegmentRequest("tt1", "42", null, null, 1, 1, Runtime);

        Assert.Empty(await service.GetSegmentsAsync(request, CancellationToken.None));
        Assert.Empty(await service.GetSegmentsAsync(request, CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task EpisodesWithoutIdsOrSeasonAreNotLookedUp()
    {
        var calls = 0;
        var service = Service(_ =>
        {
            calls++;
            return "{}";
        });

        Assert.Empty(await service.GetSegmentsAsync(new SkipSegmentRequest("tt1", "42", null, null, null, 1, Runtime), CancellationToken.None));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task AniListMalIdLookupIsBoundedBySourceTimeoutAndCachedAcrossEpisodes()
    {
        var malCalls = 0;
        var hangingAniList = new StubAniListClient(async (_, ct) =>
        {
            malCalls++;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 5114;
        });

        using var timeoutCache = new MemoryCache(new MemoryCacheOptions());
        var timeoutService = new SkipSegmentService(
            new ClientFactory(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"intro":[{"start_ms":15000,"end_ms":45000}]}""", Encoding.UTF8, "application/json")
            }))),
            timeoutCache,
            hangingAniList,
            NullLogger<SkipSegmentService>.Instance)
        {
            SourceTimeout = TimeSpan.FromMilliseconds(120)
        };

        var result = await timeoutService.GetSegmentsAsync(
            new SkipSegmentRequest(null, "42", "999", null, 1, 1, Runtime),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        // Hanging AniList timed out quickly and still returned TheIntroDB segments; timeout was NOT cached as a negative MAL ID.
        var intro = Assert.Single(result);
        Assert.Equal(MediaSegmentType.Intro, intro.Type);
        Assert.Equal(1, malCalls);
        Assert.False(timeoutCache.TryGetValue("mediarow-skip:anilist-mal:999", out _));

        // Successful MAL ID lookup is cached across episodes of the same series.
        var cachedMalCalls = 0;
        var fastAniList = new StubAniListClient((_, _) =>
        {
            cachedMalCalls++;
            return Task.FromResult<int?>(5114);
        });
        var aniSkipUrls = new List<string>();
        using var sharedCache = new MemoryCache(new MemoryCacheOptions());
        var cachedService = new SkipSegmentService(
            new ClientFactory(new Handler(req =>
            {
                aniSkipUrls.Add(req.RequestUri!.ToString());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"results":[{"skipType":"op","interval":{"startTime":10,"endTime":90},"episodeLength":1420}]}""", Encoding.UTF8, "application/json")
                });
            })),
            sharedCache,
            fastAniList,
            NullLogger<SkipSegmentService>.Instance);

        Assert.Single(await cachedService.GetSegmentsAsync(new SkipSegmentRequest(null, null, "1234", null, 1, 1, Runtime), CancellationToken.None));
        Assert.Single(await cachedService.GetSegmentsAsync(new SkipSegmentRequest(null, null, "1234", null, 1, 2, Runtime), CancellationToken.None));
        Assert.Equal(1, cachedMalCalls);
        Assert.Equal(2, aniSkipUrls.Count);
    }

    [Fact]
    public async Task MidBodyIoExceptionDegradesGracefullyWithoutThrowingAndFilterPreservesLocalSegments()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new SkipSegmentService(
            new ClientFactory(new Handler(req =>
            {
                if (req.RequestUri!.ToString().StartsWith(SkipSegmentService.TheIntroDbUrl, StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ThrowingStreamContent() });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"intro":{"start_ms":10000,"end_ms":40000}}""", Encoding.UTF8, "application/json")
                });
            })),
            cache,
            null,
            NullLogger<SkipSegmentService>.Instance);

        var segments = await service.GetSegmentsAsync(new SkipSegmentRequest("tt1", "42", null, null, 1, 1, Runtime), CancellationToken.None);
        var intro = Assert.Single(segments);
        Assert.Equal(MediaSegmentType.Intro, intro.Type);

        // Even if an unexpected exception occurs inside SkipSegmentFilter, local Intro Skipper segments are preserved.
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Imdb"] = "tt1" } };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1, RunTimeTicks = Runtime };
        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) => method.Name == "GetItemById"
            ? ((Guid)args![0]! == series.Id ? series : (Guid)args[0]! == episode.Id ? episode : null)
            : null);
        var itemCache = new DynamicItemCache(cache, NullLogger<DynamicItemCache>.Instance);
        // Null HttpClientFactory triggers NullReferenceException inside lookup -> filter must catch and preserve local segments.
        var explodingService = new SkipSegmentService(null!, cache, null, NullLogger<SkipSegmentService>.Instance);
        var filter = new SkipSegmentFilter(library, explodingService, itemCache, NullLogger<SkipSegmentFilter>.Instance)
        {
            Config = new PluginConfiguration { Enabled = true, EnableOnlineSkipSegments = true }
        };

        var localSegment = new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = episode.Id, Type = MediaSegmentType.Intro, StartTicks = 5, EndTicks = 15 };
        var ctx = BuildFilterContext("MediaSegments", "GetItemSegments", new() { ["itemId"] = episode.Id });
        ActionExecutedContext? executed = null;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            executed = new ActionExecutedContext(ctx, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<MediaSegmentDto>([localSegment]))
            };
            return Task.FromResult(executed);
        });
        var returned = Assert.IsType<QueryResult<MediaSegmentDto>>(Assert.IsType<OkObjectResult>(executed!.Result).Value);
        Assert.Equal(localSegment.Id, Assert.Single(returned.Items).Id);
    }

    [Fact]
    public async Task CallerCancellationDoesNotPoisonCacheAndConcurrentRequestsCoalesce()
    {
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new SkipSegmentService(
            new ClientFactory(new Handler(async (_, ct) =>
            {
                var attempt = Interlocked.Increment(ref calls);
                if (attempt == 1)
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }

                if (attempt == 2)
                {
                    await release.Task.WaitAsync(ct);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"intro":[{"start_ms":20000,"end_ms":50000}]}""", Encoding.UTF8, "application/json")
                };
            })),
            cache,
            null,
            NullLogger<SkipSegmentService>.Instance);

        var request = new SkipSegmentRequest(null, "77", null, null, 1, 1, Runtime);

        // 1. Solo caller cancels mid-flight -> throws OperationCanceledException and does NOT poison cache.
        using var cancelCts = new CancellationTokenSource();
        var abortedTask = service.GetSegmentsAsync(request, cancelCts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancelCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abortedTask);
        Assert.Equal(1, calls);

        // 2. Two concurrent callers coalesce into a single upstream request (#2).
        var first = service.GetSegmentsAsync(request, CancellationToken.None);
        var second = service.GetSegmentsAsync(request, CancellationToken.None);
        release.TrySetResult();
        var results = await Task.WhenAll(first, second);
        Assert.Equal(2, calls);
        Assert.Single(results[0]);
        Assert.Single(results[1]);
    }

    [Fact]
    public async Task Transient429UsesShortNegativeTtlAndSsrfRedirectIsBlocked()
    {
        var requestedClientNames = new List<string>();
        var requestUris = new List<string>();
        var rateLimitAttempt = 0;

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new SkipSegmentService(
            new ClientFactory(new Handler(req =>
            {
                requestUris.Add(req.RequestUri!.ToString());
                if (req.RequestUri!.ToString().Contains("tmdb_id=500", StringComparison.Ordinal))
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("http://127.0.0.1:8096/internal-secret");
                    return Task.FromResult(redirect);
                }

                if (Interlocked.Increment(ref rateLimitAttempt) == 1)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"intro":[{"start_ms":5000,"end_ms":25000}]}""", Encoding.UTF8, "application/json")
                });
            }), name => requestedClientNames.Add(name)),
            cache,
            null,
            NullLogger<SkipSegmentService>.Instance)
        {
            TransientNegativeTtl = TimeSpan.FromMilliseconds(40)
        };

        // Redirect to loopback is blocked and never followed.
        var redirectResult = await service.GetSegmentsAsync(new SkipSegmentRequest(null, "500", null, null, 1, 1, Runtime), CancellationToken.None);
        Assert.Empty(redirectResult);
        Assert.DoesNotContain(requestUris, uri => uri.Contains("127.0.0.1", StringComparison.Ordinal));
        Assert.All(requestedClientNames, name => Assert.Equal(OutboundHttpSecurity.ProbeClientName, name));

        // HTTP 429 uses short transient negative TTL and recovers after expiry.
        var req429 = new SkipSegmentRequest(null, "501", null, null, 1, 1, Runtime);
        Assert.Empty(await service.GetSegmentsAsync(req429, CancellationToken.None));
        await Task.Delay(80);
        Assert.Single(await service.GetSegmentsAsync(req429, CancellationToken.None));
    }

    [Fact]
    public async Task FilterAlignsHasSupportedProviderIdsWithLookupRulesAndRemapsDirectAnimeSources()
    {
        var seriesImdbOnly = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Imdb"] = "tt1111111" } };
        var epNoSeason = new Episode { Id = Guid.NewGuid(), SeriesId = seriesImdbOnly.Id, ParentIndexNumber = null, IndexNumber = 1 };
        var seriesAniListOnly = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["AniList"] = "12345" } };
        var epSeason2 = new Episode { Id = Guid.NewGuid(), SeriesId = seriesAniListOnly.Id, ParentIndexNumber = 2, IndexNumber = 1 };
        var epSeason1 = new Episode { Id = Guid.NewGuid(), SeriesId = seriesAniListOnly.Id, ParentIndexNumber = 1, IndexNumber = 1, RunTimeTicks = Runtime };

        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name != "GetItemById") return null;
            var id = (Guid)args![0]!;
            if (id == seriesImdbOnly.Id) return seriesImdbOnly;
            if (id == epNoSeason.Id) return epNoSeason;
            if (id == seriesAniListOnly.Id) return seriesAniListOnly;
            if (id == epSeason2.Id) return epSeason2;
            if (id == epSeason1.Id) return epSeason1;
            return null;
        });

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var itemCache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var directAnimeSourceId = Guid.NewGuid();
        itemCache.StoreMediaSourceMapping(directAnimeSourceId.ToString("N"), epSeason1.Id);

        var skipService = new SkipSegmentService(null!, memory, null, NullLogger<SkipSegmentService>.Instance);
        var filter = new SkipSegmentFilter(library, skipService, itemCache)
        {
            Config = new PluginConfiguration { Enabled = true, EnableOnlineSkipSegments = true }
        };

        // 1. IMDb-only episode without season -> HasSegments stays false (matches LookupAsync requiring Season != null).
        var noSeasonPb = new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = "s1", HasSegments = false }] };
        var noSeasonCtx = BuildFilterContext("MediaInfo", "GetPostedPlaybackInfo", new() { ["itemId"] = epNoSeason.Id });
        await filter.OnActionExecutionAsync(noSeasonCtx, () => Task.FromResult(new ActionExecutedContext(noSeasonCtx, [], new object()) { Result = new OkObjectResult(noSeasonPb) }));
        Assert.False(noSeasonPb.MediaSources[0].HasSegments);

        // 2. AniList-only Season 2 episode -> HasSegments stays false (matches LookupAsync requiring Season is null or <= 1).
        var s2Pb = new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = "s2", HasSegments = false }] };
        var s2Ctx = BuildFilterContext("MediaInfo", "GetPostedPlaybackInfo", new() { ["itemId"] = epSeason2.Id });
        await filter.OnActionExecutionAsync(s2Ctx, () => Task.FromResult(new ActionExecutedContext(s2Ctx, [], new object()) { Result = new OkObjectResult(s2Pb) }));
        Assert.False(s2Pb.MediaSources[0].HasSegments);

        // 3. AniList Season 1 episode -> HasSegments is set to true.
        var s1Pb = new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = "s3", HasSegments = false }] };
        var s1Ctx = BuildFilterContext("MediaInfo", "GetPostedPlaybackInfo", new() { ["itemId"] = epSeason1.Id });
        await filter.OnActionExecutionAsync(s1Ctx, () => Task.FromResult(new ActionExecutedContext(s1Ctx, [], new object()) { Result = new OkObjectResult(s1Pb) }));
        Assert.True(s1Pb.MediaSources[0].HasSegments);

        // 4. GetItemSegments with a Direct anime multi-audio MediaSourceId remaps itemId to the native Episode.Id.
        var segArgs = new Dictionary<string, object?> { ["itemId"] = directAnimeSourceId };
        var segCtx = BuildFilterContext("MediaSegments", "GetItemSegments", segArgs);
        await filter.OnActionExecutionAsync(segCtx, () => Task.FromResult(new ActionExecutedContext(segCtx, [], new object()) { Result = new OkObjectResult(new QueryResult<MediaSegmentDto>([])) }));
        Assert.Equal(epSeason1.Id, segArgs["itemId"]);
    }

    private static ActionExecutingContext BuildFilterContext(string controller, string action, Dictionary<string, object?> args) =>
        new(
            new ActionContext(
                new DefaultHttpContext(),
                new RouteData(),
                new ControllerActionDescriptor { ControllerName = controller, ActionName = action }),
            [],
            args,
            new object());

    private sealed class StubAniListClient(Func<int, CancellationToken, Task<int?>> lookup)
        : AniListClient(new ClientFactory(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)))), NullLogger<AniListClient>.Instance)
    {
        public override Task<int?> GetMalIdAsync(int anilistId, CancellationToken cancellationToken = default) => lookup(anilistId, cancellationToken);
    }

    private sealed class ThrowingStreamContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
        protected override bool TryComputeLength(out long length) { length = 100; return true; }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new ThrowingReadStream());
    }

    private sealed class ThrowingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 100;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Connection reset by peer");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("Connection reset by peer");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static SkipSegmentService Service(Func<HttpRequestMessage, string> respond) => new(
        new ClientFactory(new Handler((request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(respond(request), Encoding.UTF8, "application/json")
        }))),
        new MemoryCache(new MemoryCacheOptions()),
        null,
        NullLogger<SkipSegmentService>.Instance);

    private sealed class ClientFactory(HttpMessageHandler handler, Action<string>? onCreate = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            onCreate?.Invoke(name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send)
            : this((req, _) => send(req))
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
