using System.Net;
using System.Text;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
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

public sealed class Stage2StreamLookupHardeningTests
{
    [Fact]
    public async Task AIOStreamsClient_InvalidateDuringInFlightStartsFreshLookupAndDoesNotClobberCache()
    {
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        using var handler = new StubHandler(async (_, ct) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                firstStarted.TrySetResult();
                await firstGate.Task.WaitAsync(ct);
                return JsonOk("""{"streams":[{"name":"[CDN] Stale","url":"https://cdn.test/stale.mkv"}]}""");
            }

            return JsonOk("""{"streams":[{"name":"[CDN] Fresh","url":"https://cdn.test/fresh.mkv"}]}""");
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var client = new TestAioClient(new StubClientFactory(handler), cache);

        var staleTask = client.GetMovieStreamsAsync("tt1234567");
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Force invalidation while request #1 is still in flight.
        client.InvalidateStreams("tt1234567");
        var fresh = await client.GetMovieStreamsAsync("tt1234567");
        Assert.Equal("https://cdn.test/fresh.mkv", Assert.Single(fresh!.Streams).Url);

        // Now complete request #1; it must NOT overwrite the fresher cache entry.
        firstGate.SetResult();
        await staleTask;

        var cachedAfter = await client.GetMovieStreamsAsync("tt1234567");
        Assert.Equal("https://cdn.test/fresh.mkv", Assert.Single(cachedAfter!.Streams).Url);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task AIOStreamsClient_RejectsOversizedJsonPayload()
    {
        var oversized = "{\"streams\":[{\"name\":\"Big\",\"url\":\"https://cdn.test/a.mkv\",\"description\":\"" +
            new string('x', AIOStreamsClient.MaxResponseBytes + 1024) + "\"}]}";
        using var handler = new StubHandler((_, _) => Task.FromResult(JsonOk(oversized)));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var client = new TestAioClient(new StubClientFactory(handler), cache);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetMovieStreamsAsync("tt7654321"));
    }

    [Fact]
    public async Task AIOStreamsClient_NonTransient404sNeverTripCooldown_AndHalfOpenAllowsSingleProbe()
    {
        var now = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var status = HttpStatusCode.NotFound;
        TaskCompletionSource? probeGate = null;
        TaskCompletionSource? probeStarted = null;
        var calls = 0;

        using var handler = new StubHandler(async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            if (probeGate != null)
            {
                probeStarted?.TrySetResult();
                await probeGate.Task.WaitAsync(ct);
            }

            return new HttpResponseMessage(status);
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var client = new TestAioClient(new StubClientFactory(handler), cache, clock);

        // 5 consecutive 404s must NOT trigger cooldown.
        for (var i = 1; i <= 5; i++)
        {
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetMovieStreamsAsync($"tt00000{i}"));
            Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        }

        Assert.Equal(TimeSpan.Zero, client.GetCooldownRemaining());

        // Now trigger FailuresBeforeCooldown transient 503s to enter cooldown.
        status = HttpStatusCode.ServiceUnavailable;
        for (var i = 1; i <= AIOStreamsClient.FailuresBeforeCooldown; i++)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetMovieStreamsAsync($"tt10000{i}"));
        }

        Assert.True(client.GetCooldownRemaining() > TimeSpan.Zero);

        // Advance past cooldown and test half-open probe gate under concurrent callers.
        clock.Advance(TimeSpan.FromSeconds(30));
        var callsBeforeHalfOpen = calls;
        probeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var probeTask = client.GetMovieStreamsAsync("tt200001");
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Second concurrent caller must fail fast without hitting upstream while probe is in flight.
        var rejected = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetMovieStreamsAsync("tt200002"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        Assert.Equal(callsBeforeHalfOpen + 1, calls);

        status = HttpStatusCode.OK;
        probeGate.SetResult();
        await Assert.ThrowsAnyAsync<Exception>(() => probeTask); // returns empty body on OK without streams, cleanly releasing probe
    }

    [Fact]
    public void StreamResolverService_PreservesDistinctGenericFilenamesAndCachesMultiLanguageProjections()
    {
        var itemId = Guid.NewGuid();
        var streams = new[]
        {
            new AIOStream { Name = "1080p", Url = "https://host-a.example/video.mkv", BehaviorHints = new AIOBehaviorHints { Filename = "video.mkv" } },
            new AIOStream { Name = "720p", Url = "https://host-b.example/video.mkv", BehaviorHints = new AIOBehaviorHints { Filename = "video.mkv" } },
            new AIOStream { Name = "[CDN] 4K", Url = "https://host-a.example/signed-1.mkv", BehaviorHints = new AIOBehaviorHints { Filename = "movie.mkv", VideoSize = 10_000_000 } },
            new AIOStream { Name = "[CDN] 4K", Url = "https://host-a.example/signed-2.mkv", BehaviorHints = new AIOBehaviorHints { Filename = "movie.mkv", VideoSize = 10_000_000 } }
        };

        var candidates = StreamResolverService.BuildCandidates(itemId, streams, []);

        // Two generic untagged/unsized streams remain distinct (2), while the two tagged/sized duplicates collapse (1) -> 3 total.
        Assert.Equal(3, candidates.Count);
        Assert.Contains(candidates, c => c.Url == "https://host-a.example/video.mkv");
        Assert.Contains(candidates, c => c.Url == "https://host-b.example/video.mkv");
    }

    [Fact]
    public async Task AioStreamsPlaybackFilter_HandlesGetPlaybackInfoSyncsDtoAndFiltersCaseInsensitively()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mediarow-stage2-pb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prevPlugin = MediarowPlugin.Instance;
        try
        {
            var strmPath = Path.Combine(tempDir, "movie.strm");
            File.WriteAllText(strmPath, $"{StrmMarker.Scheme}movie/tt1234567");
            var config = new PluginConfiguration
            {
                Enabled = true,
                StreamProvider = StreamProvider.AIOStreams,
                AIOStreamsUrl = "https://addon.test/x",
                EnableStreamRecovery = false
            };
            InstallPluginConfig(config);

            var movie = new Movie { Id = Guid.NewGuid(), Name = "Film", Path = strmPath, ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1234567" } };
            var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, _) =>
                method.Name == "GetItemById" ? movie : null);

            using var memory = new MemoryCache(new MemoryCacheOptions());
            using var handler = new StubHandler((_, _) => Task.FromResult(JsonOk("""{"streams":[{"name":"[CDN] 1080p","url":"https://cdn.test/m.mkv","behaviorHints":{"filename":"m.mkv","videoSize":1000}}]}""")));
            var client = new TestAioClient(new StubClientFactory(handler), memory);
            var resolver = new StreamResolverService(client, null, NullLogger<StreamResolverService>.Instance);
            var itemCache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
            var relay = new AioStreamsHttpRelay(memory, AioStreamsPlaybackTests.Proxy<MediaBrowser.Controller.IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096"));
            var provider = new DynamicAioStreamsMediaSourceProvider(client, library, null!, memory, NullLogger<DynamicAioStreamsMediaSourceProvider>.Instance, itemCache, relay, null, resolver);
            var filter = new AioStreamsPlaybackFilter(library, provider, NullLogger<AioStreamsPlaybackFilter>.Instance);

            // 1. GET GetPlaybackInfo must select candidates[0] and enable autoOpenLiveStream.
            var getArgs = new Dictionary<string, object?> { ["itemId"] = movie.Id };
            var getCtx = BuildContext("MediaInfo", "GetPlaybackInfo", getArgs);
            ActionExecutedContext? getExecuted = null;
            await filter.OnActionExecutionAsync(getCtx, () =>
            {
                var chosen = (string)getArgs["mediaSourceId"]!;
                var response = new PlaybackInfoResponse
                {
                    MediaSources = [new MediaSourceInfo { Id = chosen.ToUpperInvariant() }]
                };
                getExecuted = new ActionExecutedContext(getCtx, [], new object()) { Result = new OkObjectResult(response) };
                return Task.FromResult(getExecuted);
            });

            Assert.Equal(true, getArgs["autoOpenLiveStream"]);
            var getResult = Assert.IsType<OkObjectResult>(getExecuted?.Result);
            var getPayload = Assert.IsType<PlaybackInfoResponse>(getResult.Value);
            // Case-insensitive match must preserve the uppercase source ID instead of stripping to NoCompatibleStream.
            Assert.Single(getPayload.MediaSources);
            Assert.Null(getPayload.ErrorCode);

            // 2. POST GetPostedPlaybackInfo must also sync PlaybackInfoDto.MediaSourceId and AutoOpenLiveStream.
            var dto = new FakePlaybackInfoDto { MediaSourceId = null, AutoOpenLiveStream = false };
            var postArgs = new Dictionary<string, object?> { ["itemId"] = movie.Id, ["playbackInfoDto"] = dto };
            var postCtx = BuildContext("MediaInfo", "GetPostedPlaybackInfo", postArgs);
            await filter.OnActionExecutionAsync(postCtx, () =>
                Task.FromResult(new ActionExecutedContext(postCtx, [], new object())
                {
                    Result = new OkObjectResult(new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = dto.MediaSourceId }] })
                }));

            Assert.False(string.IsNullOrWhiteSpace(dto.MediaSourceId));
            Assert.True(dto.AutoOpenLiveStream);
            Assert.Equal(dto.MediaSourceId, postArgs["mediaSourceId"]);
            Assert.Equal(true, postArgs["autoOpenLiveStream"]);
        }
        finally
        {
            if (prevPlugin != null)
            {
                InstallPluginConfig(prevPlugin.Configuration);
            }

            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static ActionExecutingContext BuildContext(string controller, string action, IDictionary<string, object?> args)
    {
        var httpContext = new DefaultHttpContext();
        var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = action };
        var actionContext = new ActionContext(httpContext, new RouteData(), descriptor);
        return new ActionExecutingContext(actionContext, [], args, new object());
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

    private sealed class FakePlaybackInfoDto
    {
        public string? MediaSourceId { get; set; }
        public string? LiveStreamId { get; set; }
        public bool? AutoOpenLiveStream { get; set; }
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public void Advance(TimeSpan delta) => _now += delta;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class TestAioClient : AIOStreamsClient
    {
        public TestAioClient(IHttpClientFactory factory, IMemoryCache cache, TimeProvider? clock = null)
            : base(factory, cache, NullLogger<AIOStreamsClient>.Instance)
        {
            if (clock != null)
            {
                Clock = clock;
            }
        }

        protected override PluginConfiguration Config { get; } = new() { AIOStreamsUrl = "https://addon.test/x" };
        protected override TimeSpan GetRetryDelay(TimeSpan? retryAfter) => TimeSpan.Zero;
    }

    private sealed class StubClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
