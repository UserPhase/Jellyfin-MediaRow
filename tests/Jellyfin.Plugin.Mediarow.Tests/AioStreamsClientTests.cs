using System.Diagnostics;
using System.Net;
using System.Text;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class AioStreamsClientTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ConcurrentLookups_ShareOneRequest_AndSurviveCallerCancellation()
    {
        var handler = new SlowStreamsHandler();
        var client = new TestClient(new HandlerFactory(handler), new MemoryCache(new MemoryCacheOptions()));

        using var cancelled = new CancellationTokenSource();
        var prefetch = client.GetMovieStreamsAsync("tt0816692", cancelled.Token);
        var details = client.GetMovieStreamsAsync("tt0816692");
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prefetch);

        handler.Release.SetResult();
        var response = await details;
        var cached = await client.GetMovieStreamsAsync("tt0816692");

        Assert.Equal(1, handler.Calls);
        Assert.Single(response!.Streams!);
        Assert.Single(cached!.Streams!);
    }

    [Fact]
    public async Task LookupSharesDeadlineAcrossHeadersRetryAndBody()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var body = new StalledBody();
        using var handler = new BodyHandler(body);
        var client = new TestClient(new HandlerFactory(handler), cache);
        client.SetTimeout(350);

        var started = Stopwatch.GetTimestamp();
        var pending = client.GetMovieStreamsAsync("tt0816692");
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(HttpStatusCode.GatewayTimeout, error.StatusCode);
        Assert.True(body.Cancelled.Task.IsCompletedSuccessfully);
        Assert.Equal(2, handler.Calls);
        output.WriteLine($"Transient HTTP failure and stalled body finished in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms (350 ms total budget).");
    }

    [Fact]
    public async Task CachedSnapshotIsolatedFromMutableClientResponsesAndLanguageRanking()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var handler = new PayloadHandler("""
            {"streams":[{"name":"English","url":"https://cdn.test/en.mkv","behaviorHints":{"proxyHeaders":{"request":{"X-Test":"original"}}}},
            {"name":"Japanese","url":"https://cdn.test/ja.mkv"}]}
            """);
        var client = new TestClient(new HandlerFactory(handler), cache);
        var item = Guid.NewGuid();
        var title = new StreamTitle("tt0816692");
        var resolver = new StreamResolverService(client, null, NullLogger<StreamResolverService>.Instance);
        var english = await resolver.ResolveAsync(item, title, ["en"], false, default);
        var copy = (await client.GetMovieStreamsAsync(title.ImdbId))!;
        copy.Streams[0].BehaviorHints!.ProxyHeaders!.Request!["X-Test"] = "changed";
        copy.Streams.Clear();

        var japanese = await resolver.ResolveAsync(item, title, ["ja"], false, default);
        Assert.Equal("English", english.Candidates[0].DisplayName);
        Assert.Equal("original", english.Candidates[0].Headers["X-Test"]);
        Assert.Equal("Japanese", japanese.Candidates[0].DisplayName);
        Assert.Equal(2, japanese.Candidates.Count);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ProfileWarmStreamResolution()
    {
        const int count = 64;
        const int iterations = 1000;
        var streams = Enumerable.Range(0, count).Select(i =>
            $$"""{"name":"[CDN] English","description":"English 1080p WEB-DL","url":"https://cdn.test/movie-{{i}}.mkv","behaviorHints":{"filename":"movie-{{i}}.mkv","videoSize":4294967296} }""");
        using var handler = new PayloadHandler("{\"streams\":[" + string.Join(',', streams) + "]}");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var client = new TestClient(new HandlerFactory(handler), cache);
        var resolver = new StreamResolverService(client, null, NullLogger<StreamResolverService>.Instance);
        var item = Guid.NewGuid();
        var title = new StreamTitle("tt0816692");
        string[] languages = ["en", "ja"];
        for (var i = 0; i < 100; i++)
        {
            await resolver.ResolveAsync(item, title, languages, false, default);
        }

        var timings = new double[iterations];
        var before = GC.GetAllocatedBytesForCurrentThread();
        StreamResolution? result = null;
        for (var i = 0; i < iterations; i++)
        {
            var timestamp = Stopwatch.GetTimestamp();
            result = await resolver.ResolveAsync(item, title, languages, false, default);
            timings[i] = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
        }

        var allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
        Array.Sort(timings);
        output.WriteLine($"Warm resolver ({count} streams, {iterations} requests): p50={timings[499]:F4} ms, p95={timings[949]:F4} ms, p99={timings[989]:F4} ms, {allocated} bytes/request, {handler.Calls} upstream request(s).");
        Assert.Equal(count, result!.Candidates.Count);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class TestClient(IHttpClientFactory factory, IMemoryCache cache)
        : AIOStreamsClient(factory, cache, NullLogger<AIOStreamsClient>.Instance)
    {
        protected override PluginConfiguration Config { get; } = new() { AIOStreamsUrl = "http://aio.test" };

        public void SetTimeout(int milliseconds) => Config.AioStreamsLookupTimeoutMs = milliseconds;

        protected override TimeSpan GetRetryDelay(TimeSpan? retryAfter) => TimeSpan.Zero;
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class PayloadHandler(string payload) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class BodyHandler(Stream body) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++Calls == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
        }
    }

    private sealed class StalledBody : MemoryStream
    {
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
            finally
            {
                Cancelled.TrySetResult();
            }
        }
    }

    private sealed class SlowStreamsHandler : HttpMessageHandler
    {
        private int _calls;

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls => _calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"streams\":[{\"name\":\"1080p\",\"url\":\"https://cdn.test/a.mkv\"}]}", Encoding.UTF8, "application/json")
            };
        }
    }
}
