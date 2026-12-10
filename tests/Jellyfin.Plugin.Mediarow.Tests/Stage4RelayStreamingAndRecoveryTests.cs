using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class Stage4RelayStreamingAndRecoveryTests
{
    private static AioStreamsHttpRelay CreateRelay(IMemoryCache memory) =>
        new(memory, AioStreamsPlaybackTests.Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096"));

    [Fact]
    public void Relay_IsolatesConcurrentViewerTicketsAndRevokesChildHlsTicketsOnClose()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var relay = CreateRelay(memory);
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer tok" };
        var recovery = new StreamRecoveryKey(Guid.NewGuid(), new StreamTitle("tt1234567"), "file:CDN|show.m3u8|1000");

        var viewerAUrl = relay.Register("https://cdn.example/hls/master.m3u8", headers, isManifest: true, recovery: recovery);
        var viewerBUrl = relay.Register("https://cdn.example/hls/master.m3u8", headers, isManifest: true, recovery: recovery);
        var ticketA = viewerAUrl.Split('/').Last();
        var ticketB = viewerBUrl.Split('/').Last();

        Assert.NotEqual(ticketA, ticketB);

        var manifest = "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"keys/k.bin\"\n#EXTINF:4,\nseg1.ts\n";
        var rewrittenA = relay.RewriteManifest(manifest, new Uri("https://cdn.example/hls/master.m3u8"), headers, ticketA);
        var rewrittenB = relay.RewriteManifest(manifest, new Uri("https://cdn.example/hls/master.m3u8"), headers, ticketB);

        var childrenA = ExtractTickets(rewrittenA);
        var childrenB = ExtractTickets(rewrittenB);
        Assert.Equal(2, childrenA.Length);
        Assert.Equal(2, childrenB.Length);
        Assert.DoesNotContain(childrenA[0], childrenB);

        // Closing Viewer A must revoke A's root and all of A's child tickets without touching Viewer B.
        relay.RevokeUrl(viewerAUrl);
        Assert.Null(relay.Get(ticketA));
        Assert.All(childrenA, child => Assert.Null(relay.Get(child)));
        Assert.NotNull(relay.Get(ticketB));
        Assert.All(childrenB, child => Assert.NotNull(relay.Get(child)));
    }

    [Fact]
    public async Task SourceController_DropsStaleIfRangeAfter403RecoveryAndPreservesRange()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var relay = CreateRelay(memory);
        var itemId = Guid.NewGuid();
        var title = new StreamTitle("tt1234567");
        var freshCandidate = new AIOStream
        {
            Name = "[CDN] 1080p",
            Url = "https://cdn.example/fresh-signed/movie.mkv",
            BehaviorHints = new AIOBehaviorHints { Filename = "movie.mkv", VideoSize = 5000 }
        };
        var stableKey = StreamResolverService.GetStableKey(freshCandidate, new Dictionary<string, string>());
        var recovery = new StreamRecoveryKey(itemId, title, stableKey);
        var ticket = relay.Register("https://cdn.example/expired-signed/movie.mkv", new Dictionary<string, string>(), recovery: recovery)
            .Split('/').Last();

        var seenRequests = new List<(string Url, string? Range, string? IfRange)>();
        using var handler = new StubHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            var range = request.Headers.Range?.ToString();
            var ifRange = request.Headers.IfRange?.ToString();
            seenRequests.Add((url, range, ifRange));

            if (url.Contains("expired-signed", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            };
            partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 103, 5000);
            partial.Headers.AcceptRanges.Add("bytes");
            return Task.FromResult(partial);
        });

        var resolver = new StreamResolverService(new SingleAddon(freshCandidate), null, NullLogger<StreamResolverService>.Instance);
        var http = CreateLoopbackContext();
        http.Request.Headers["Range"] = "bytes=100-103";
        http.Request.Headers["If-Range"] = "\"stale-etag\"";
        var controller = new AioStreamsSourceController(relay, new StubClientFactory(handler), NullLogger<AioStreamsSourceController>.Instance, resolver)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var result = await controller.GetSource(ticket, CancellationToken.None);
        Assert.IsType<EmptyResult>(result);
        Assert.Equal(206, http.Response.StatusCode);
        Assert.Equal(2, seenRequests.Count);
        Assert.Equal("\"stale-etag\"", seenRequests[0].IfRange);
        Assert.Equal("bytes=100-103", seenRequests[1].Range);
        Assert.Null(seenRequests[1].IfRange);
    }

    [Fact]
    public async Task SourceController_RetriesWithoutRangeWhenExtensionlessManifestReturns206()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var relay = CreateRelay(memory);
        var ticket = relay.Register("https://cdn.example/stream-manifest", new Dictionary<string, string>(), isManifest: false)
            .Split('/').Last();

        var calls = 0;
        using var handler = new StubHandler(request =>
        {
            calls++;
            if (request.Headers.Range != null)
            {
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StringContent("#EXTM3U\n#EXTIN", Encoding.UTF8, "application/vnd.apple.mpegurl")
                };
                return Task.FromResult(partial);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("#EXTM3U\n#EXTINF:4,\nseg1.ts\n#EXT-X-ENDLIST\n", Encoding.UTF8, "application/vnd.apple.mpegurl")
            });
        });

        var http = CreateLoopbackContext();
        http.Request.Headers["Range"] = "bytes=0-15";
        var controller = new AioStreamsSourceController(relay, new StubClientFactory(handler), NullLogger<AioStreamsSourceController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var content = Assert.IsType<ContentResult>(await controller.GetSource(ticket, CancellationToken.None));
        Assert.Equal(2, calls);
        Assert.Equal("application/vnd.apple.mpegurl", content.ContentType);
        Assert.Contains("#EXT-X-ENDLIST", content.Content);
    }

    [Fact]
    public async Task SourceController_DoesNotRetryPolicyBlockedRedirectAndAbortsStalledStream()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var relay = CreateRelay(memory);

        // 1. Policy-blocked SSRF redirect must return 502 immediately (1 upstream call, no retry).
        var ssrfTicket = relay.Register("https://cdn.example/redir.mkv", new Dictionary<string, string>()).Split('/').Last();
        var redirectCalls = 0;
        using var ssrfHandler = new StubHandler(_ =>
        {
            redirectCalls++;
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data/");
            return Task.FromResult(redirect);
        });
        var ssrfController = new AioStreamsSourceController(relay, new StubClientFactory(ssrfHandler), NullLogger<AioStreamsSourceController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = CreateLoopbackContext() }
        };
        var ssrfResult = Assert.IsType<StatusCodeResult>(await ssrfController.GetSource(ssrfTicket, CancellationToken.None));
        Assert.Equal(502, ssrfResult.StatusCode);
        Assert.Equal(1, redirectCalls);

        // 2. Stalled upstream stream must trip StreamReadIdleTimeout instead of hanging.
        var stallTicket = relay.Register("https://cdn.example/stall.mkv", new Dictionary<string, string>()).Split('/').Last();
        using var stalledBody = new NeverEndingStallStream();
        using var stallHandler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stalledBody)
        }));
        var stallController = new AioStreamsSourceController(relay, new StubClientFactory(stallHandler), NullLogger<AioStreamsSourceController>.Instance)
        {
            StreamReadIdleTimeout = TimeSpan.FromMilliseconds(100),
            ControllerContext = new ControllerContext { HttpContext = CreateLoopbackContext() }
        };

        var stallResult = await stallController.GetSource(stallTicket, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(stallResult is StatusCodeResult { StatusCode: 502 } or EmptyResult);
    }

    private static DefaultHttpContext CreateLoopbackContext()
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Host = new HostString("127.0.0.1", 8096);
        http.Request.Method = "GET";
        http.Response.Body = new MemoryStream();
        return http;
    }

    private static string[] ExtractTickets(string rewritten) =>
        Regex.Matches(rewritten, @"/Mediarow/AIOStreams/Source/([a-f0-9]+(?:\.[A-Za-z0-9]+)?)")
            .Select(match => match.Groups[1].Value)
            .ToArray();

    private sealed class NeverEndingStallStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SingleAddon(AIOStream stream) : IAIOStreamsClient
    {
        public bool IsConfigured => true;
        public void InvalidateStreams(string imdbId, int? season = null, int? episode = null) { }
        public Task<AIOStreamsResponse?> GetMovieStreamsAsync(string imdbId, CancellationToken cancellationToken = default)
            => Task.FromResult<AIOStreamsResponse?>(new AIOStreamsResponse { Streams = [stream] });
        public Task<AIOStreamsResponse?> GetEpisodeStreamsAsync(string imdbId, int season, int episode, CancellationToken cancellationToken = default)
            => GetMovieStreamsAsync(imdbId, cancellationToken);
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
