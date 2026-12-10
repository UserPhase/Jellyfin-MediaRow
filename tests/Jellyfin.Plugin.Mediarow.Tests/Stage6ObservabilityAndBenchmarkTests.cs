using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public class Stage6ObservabilityAndBenchmarkTests
{
    [Fact]
    public void PlaybackTraceCorrelatesRequestAndRecordsServerTiming()
    {
        PlaybackTrace.Reset();
        var itemId = Guid.NewGuid();
        var resolveContext = new DefaultHttpContext();
        resolveContext.Request.Headers[PlaybackTrace.HeaderName] = "play123abc";

        var playId = PlaybackTrace.ForRequest(resolveContext, itemId);
        Assert.Equal("play123abc", playId);
        Assert.Equal("play123abc", resolveContext.Response.Headers[PlaybackTrace.HeaderName].ToString());

        PlaybackTrace.Remember(itemId, playId, playbackInfo: true);
        PlaybackTrace.AddServerTiming(resolveContext, "mr-resolve", 12.5);
        Assert.Contains("mr-resolve;dur=12.5", resolveContext.Response.Headers["Server-Timing"].ToString());

        // Subsequent request without the header recalls the same play ID via itemId.
        var nextContext = new DefaultHttpContext();
        Assert.Equal("play123abc", PlaybackTrace.ForRequest(nextContext, itemId));
        Assert.NotNull(PlaybackTrace.SincePlaybackInfoMs(itemId));

        // Reject invalid header characters (header injection / control chars).
        Assert.Null(PlaybackTrace.Sanitize("bad\r\nheader"));
        Assert.Null(PlaybackTrace.Sanitize("has space"));
    }

    [Fact]
    public void RelayPropagatesPlayIdAndLogsRangeTtfbWithoutLeakingUrl()
    {
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var logger = new ListLogger<AioStreamsSourceController>(logs);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var relay = new AioStreamsHttpRelay(cache, LoopbackHost());

        var secretUrl = "https://cdn.example.test/video.mkv?token=SUPER_SECRET_RELAY_TOKEN";
        var localUrl = relay.Register(secretUrl, new Dictionary<string, string>(), playId: "play998877");
        var ticket = localUrl[(localUrl.LastIndexOf('/') + 1)..];
        var target = relay.Get(ticket);
        Assert.NotNull(target);
        Assert.Equal("play998877", target!.PlayId);

        // Child HLS tickets inherit parent PlayId automatically.
        var rewritten = relay.RewriteManifest("#EXTM3U\nseg0.ts\n", new Uri("https://cdn.example.test/live/master.m3u8"),
            new Dictionary<string, string>(), ticket);
        var childUrl = rewritten.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last();
        var childTicket = childUrl[(childUrl.LastIndexOf('/') + 1)..];
        Assert.Equal("play998877", relay.Get(childTicket)?.PlayId);

        // Controller logs playId, ticket prefix, range, status, and ttfb without leaking secretUrl.
        using var handler = new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            };
            resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(100, 103, 1000);
            return Task.FromResult(resp);
        });
        var controller = new AioStreamsSourceController(relay, new StubFactory(handler), logger)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        controller.HttpContext.Request.Host = new HostString("127.0.0.1", 8096);
        controller.HttpContext.Request.Method = "GET";
        controller.HttpContext.Request.Headers.Range = "bytes=100-103";

        controller.GetSource(ticket, CancellationToken.None).GetAwaiter().GetResult();

        Assert.Contains(logs, e =>
            e.Level == LogLevel.Debug &&
            e.Message.Contains("play998877", StringComparison.Ordinal) &&
            e.Message.Contains(ticket[..8], StringComparison.Ordinal) &&
            e.Message.Contains("range=bytes=100-103", StringComparison.Ordinal) &&
            e.Message.Contains("status=206", StringComparison.Ordinal) &&
            e.Message.Contains("ttfb=", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, e => e.Message.Contains("SUPER_SECRET_RELAY_TOKEN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LanguagePlaybackStartConsumerLogsPlayModeAndCorrelatedPlayId()
    {
        PlaybackTrace.Reset();
        Assert.Equal("DirectPlay", LanguagePlaybackStartConsumer.FormatPlayMode(PlayMethod.DirectPlay));
        Assert.Equal("Remux", LanguagePlaybackStartConsumer.FormatPlayMode(PlayMethod.DirectStream));
        Assert.Equal("Transcode", LanguagePlaybackStartConsumer.FormatPlayMode(PlayMethod.Transcode));
        Assert.Equal("Unknown", LanguagePlaybackStartConsumer.FormatPlayMode(null));

        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var consumer = new LanguagePlaybackStartConsumer(
            cache,
            NullProxy<ISessionManager>(),
            NullProxy<IMediaSourceManager>(),
            new ListLogger<LanguagePlaybackStartConsumer>(logs))
        {
            Config = new PluginConfiguration { Enabled = true, CorrectTracksAfterPlaybackStart = false }
        };

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Mode Test" };
        PlaybackTrace.Remember(movie.Id, "playmode42", playbackInfo: true);
        var session = new SessionInfo(null!, null!) { PlayState = new PlayerStateInfo { PlayMethod = PlayMethod.DirectStream } };
        await consumer.OnEvent(new PlaybackStartEventArgs { Item = movie, Session = session });

        Assert.Contains(logs, e =>
            e.Level == LogLevel.Debug &&
            e.Message.Contains("playmode42", StringComparison.Ordinal) &&
            e.Message.Contains("mode=Remux", StringComparison.Ordinal) &&
            e.Message.Contains("sincePlaybackInfoMs=", StringComparison.Ordinal));
    }

    private static IServerApplicationHost LoopbackHost() => Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");
    private static T NullProxy<T>() where T : class => Proxy<T>.Create((_, _) => null);

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class ListLogger<T>(ConcurrentQueue<(LogLevel, string)> entries) : ILogger<T>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => entries.Enqueue((logLevel, formatter(state, exception)));
        private sealed class NullScope : IDisposable { public static readonly NullScope Instance = new(); public void Dispose() { } }
    }

    private class Proxy<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[]?, object?> _handler = null!;
        public static T Create(Func<MethodInfo, object?[]?, object?> handler)
        {
            var proxy = DispatchProxy.Create<T, Proxy<T>>();
            ((Proxy<T>)(object)proxy)._handler = handler;
            return proxy;
        }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _handler(targetMethod!, args);
    }
}
