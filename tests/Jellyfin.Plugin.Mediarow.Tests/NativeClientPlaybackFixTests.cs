using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Serialization;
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

public sealed class NativeClientPlaybackFixTests
{
    [Fact]
    public async Task RelayedNonHlsStream_AllowsDirectPlayAndSanitizesClonedDtoWithoutMutatingLiveStream()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "mediarow-native-" + Guid.NewGuid().ToString("N") + ".strm");
        try
        {
            await File.WriteAllTextAsync(tempPath, $"{StrmMarker.Scheme}movie/tt1234567");
            var movie = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Direct Play Movie",
                Path = tempPath,
                ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1234567" }
            };

            var config = new PluginConfiguration
            {
                Enabled = true,
                StreamProvider = StreamProvider.AIOStreams,
                AIOStreamsUrl = "https://addon.test/x",
                EnableStreamRecovery = true
            };
            using var env = CreateEnv(movie, config,
                new AIOStream
                {
                    Name = "[RD+] 4K HDR",
                    Url = "https://cdn.example/Movie.2024.2160p.mkv",
                    BehaviorHints = new AIOBehaviorHints { Filename = "Movie.2024.2160p.mkv", VideoSize = 15_000_000_000 }
                },
                probeContainer: "matroska,webm");

            var candidates = (await env.Provider.GetMediaSources(movie, default)).ToArray();
            Assert.Single(candidates);

            using var opened = await env.Provider.OpenMediaSource(candidates[0].OpenToken, [], default);
            Assert.True(opened.MediaSource.SupportsDirectPlay);
            Assert.Equal(MediaProtocol.Http, opened.MediaSource.Protocol);
            Assert.True(opened.MediaSource.IsRemote);
            Assert.StartsWith("http://127.0.0.1:8096/Mediarow/AIOStreams/Source/", opened.MediaSource.Path);

            var filter = new AioStreamsPlaybackFilter(env.Library, env.Provider, NullLogger<AioStreamsPlaybackFilter>.Instance, env.ItemCache);
            var http = new DefaultHttpContext();
            var args = new Dictionary<string, object?>
            {
                ["itemId"] = movie.Id,
                ["mediaSourceId"] = candidates[0].Id.ToUpperInvariant(),
                ["playbackInfoDto"] = new FakePlaybackInfoDto { MediaSourceId = candidates[0].Id.ToUpperInvariant() }
            };
            var ctx = BuildContext(http, "MediaInfo", "GetPostedPlaybackInfo", args);

            // Simulate Jellyfin returning the live opened MediaSource directly (as MediaInfoController.GetPostedPlaybackInfo does).
            var playSessionId = Guid.NewGuid().ToString("N");
            ActionExecutedContext? executed = null;
            await filter.OnActionExecutionAsync(ctx, () =>
            {
                // Verify uppercase mediaSourceId was canonicalized to candidate.Id's exact casing.
                Assert.Equal(candidates[0].Id, args["mediaSourceId"]);
                Assert.Equal(candidates[0].Id, ((FakePlaybackInfoDto)args["playbackInfoDto"]!).MediaSourceId);
                Assert.Equal(true, args["autoOpenLiveStream"]);

                var response = new PlaybackInfoResponse
                {
                    PlaySessionId = playSessionId,
                    MediaSources = [opened.MediaSource]
                };
                executed = new ActionExecutedContext(ctx, [], new object()) { Result = new OkObjectResult(response) };
                return Task.FromResult(executed);
            });

            var result = Assert.IsType<PlaybackInfoResponse>(Assert.IsType<OkObjectResult>(executed!.Result).Value);
            var returned = Assert.Single(result.MediaSources);

            // Client-facing DTO routes through /Videos/{id}/stream?static=true instead of 127.0.0.1 or APPLICATION_M3U8.
            Assert.NotSame(opened.MediaSource, returned);
            Assert.True(returned.SupportsDirectPlay);
            Assert.Equal(MediaProtocol.File, returned.Protocol);
            Assert.False(returned.IsRemote);
            Assert.Equal("Movie.2024.2160p.mkv", returned.Path);

            // Internal live RemoteStream remains intact for Jellyfin's VideosController -> GetStaticRemoteStreamResult.
            Assert.Equal(MediaProtocol.Http, opened.MediaSource.Protocol);
            Assert.True(opened.MediaSource.IsRemote);
            Assert.StartsWith("http://127.0.0.1:8096/Mediarow/AIOStreams/Source/", opened.MediaSource.Path);

            // Jellyfin Android calls Videos/{id}/stream?static=true&playSessionId=...&mediaSourceId=... without liveStreamId.
            var videoArgs = new Dictionary<string, object?>
            {
                ["itemId"] = movie.Id,
                ["static"] = true,
                ["playSessionId"] = playSessionId,
                ["mediaSourceId"] = candidates[0].Id.ToUpperInvariant(),
                ["liveStreamId"] = null
            };
            var videoCtx = BuildContext(new DefaultHttpContext(), "Videos", "GetVideoStream", videoArgs);
            await filter.OnActionExecutionAsync(videoCtx, () => Task.FromResult(new ActionExecutedContext(videoCtx, [], new object())));
            Assert.Equal(opened.MediaSource.LiveStreamId, videoArgs["liveStreamId"]);
            Assert.Equal(candidates[0].Id, videoArgs["mediaSourceId"]);

            // Once the live stream closes, VideosController bridging no longer attaches the closed liveStreamId.
            await opened.Close();
            var afterCloseArgs = new Dictionary<string, object?>
            {
                ["itemId"] = movie.Id,
                ["static"] = true,
                ["playSessionId"] = playSessionId,
                ["mediaSourceId"] = candidates[0].Id,
                ["liveStreamId"] = null
            };
            var afterCloseCtx = BuildContext(new DefaultHttpContext(), "Videos", "GetVideoStream", afterCloseArgs);
            await filter.OnActionExecutionAsync(afterCloseCtx, () => Task.FromResult(new ActionExecutedContext(afterCloseCtx, [], new object())));
            Assert.Null(afterCloseArgs["liveStreamId"]);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task RelayedHlsManifest_KeepsSupportsDirectPlayFalseAndScrubsLoopbackPath()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "mediarow-hls-" + Guid.NewGuid().ToString("N") + ".strm");
        try
        {
            await File.WriteAllTextAsync(tempPath, $"{StrmMarker.Scheme}movie/tt7654321");
            var movie = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "HLS Movie",
                Path = tempPath,
                ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt7654321" }
            };

            var config = new PluginConfiguration
            {
                Enabled = true,
                StreamProvider = StreamProvider.AIOStreams,
                AIOStreamsUrl = "https://addon.test/x",
                EnableStreamRecovery = true
            };
            using var env = CreateEnv(movie, config,
                new AIOStream
                {
                    Name = "[HLS] 1080p",
                    Url = "https://cdn.example/live/master.m3u8"
                },
                probeContainer: "hls");

            var candidates = (await env.Provider.GetMediaSources(movie, default)).ToArray();
            using var opened = await env.Provider.OpenMediaSource(candidates[0].OpenToken, [], default);

            Assert.False(opened.MediaSource.SupportsDirectPlay);

            var filter = new AioStreamsPlaybackFilter(env.Library, env.Provider, NullLogger<AioStreamsPlaybackFilter>.Instance, env.ItemCache);
            var ctx = BuildContext(new DefaultHttpContext(), "MediaInfo", "GetPostedPlaybackInfo", new Dictionary<string, object?>
            {
                ["itemId"] = movie.Id
            });
            ActionExecutedContext? executed = null;
            await filter.OnActionExecutionAsync(ctx, () =>
            {
                executed = new ActionExecutedContext(ctx, [], new object())
                {
                    Result = new OkObjectResult(new PlaybackInfoResponse
                    {
                        PlaySessionId = "hls-session",
                        MediaSources = [opened.MediaSource]
                    })
                };
                return Task.FromResult(executed);
            });

            var returned = Assert.Single(Assert.IsType<PlaybackInfoResponse>(Assert.IsType<OkObjectResult>(executed!.Result).Value).MediaSources);
            Assert.False(returned.SupportsDirectPlay);
            Assert.Equal(MediaProtocol.Http, returned.Protocol);
            Assert.DoesNotContain("127.0.0.1", returned.Path, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("http://127.0.0.1:8096/Mediarow/AIOStreams/Source/", opened.MediaSource.Path);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task NonRelayedDirectPlay_RewritesOnlyForJellyfinAndroidMobileNotAndroidTvOrDesktop()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "mediarow-direct-" + Guid.NewGuid().ToString("N") + ".strm");
        try
        {
            await File.WriteAllTextAsync(tempPath, $"{StrmMarker.Scheme}movie/tt1122334");
            var movie = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Direct CDN Movie",
                Path = tempPath,
                ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1122334" }
            };

            var config = new PluginConfiguration
            {
                Enabled = true,
                StreamProvider = StreamProvider.AIOStreams,
                AIOStreamsUrl = "https://addon.test/x",
                EnableStreamRecovery = false
            };
            using var env = CreateEnv(movie, config,
                new AIOStream
                {
                    Name = "[CDN] 1080p",
                    Url = "https://cdn.example/direct.mkv",
                    BehaviorHints = new AIOBehaviorHints { Filename = "direct.mkv", VideoSize = 2_000_000_000 }
                },
                probeContainer: "matroska");

            var candidates = (await env.Provider.GetMediaSources(movie, default)).ToArray();
            using var opened = await env.Provider.OpenMediaSource(candidates[0].OpenToken, [], default);
            Assert.True(opened.MediaSource.SupportsDirectPlay);
            Assert.Equal("https://cdn.example/direct.mkv", opened.MediaSource.Path);

            var filter = new AioStreamsPlaybackFilter(env.Library, env.Provider, NullLogger<AioStreamsPlaybackFilter>.Instance, env.ItemCache);

            // Jellyfin Android mobile: rewritten to File/IsRemote=false so ExoPlayer does not force APPLICATION_M3U8.
            var androidHttp = new DefaultHttpContext();
            androidHttp.Request.Headers["Authorization"] = "MediaBrowser Client=\"Jellyfin Android\", Device=\"Pixel\", DeviceId=\"dev1\", Version=\"2.6.0\"";
            var androidCtx = BuildContext(androidHttp, "MediaInfo", "GetPostedPlaybackInfo", new Dictionary<string, object?> { ["itemId"] = movie.Id });
            ActionExecutedContext? androidExecuted = null;
            await filter.OnActionExecutionAsync(androidCtx, () =>
            {
                androidExecuted = new ActionExecutedContext(androidCtx, [], new object())
                {
                    Result = new OkObjectResult(new PlaybackInfoResponse { PlaySessionId = "and-sess", MediaSources = [opened.MediaSource] })
                };
                return Task.FromResult(androidExecuted);
            });
            var androidSource = Assert.Single(Assert.IsType<PlaybackInfoResponse>(Assert.IsType<OkObjectResult>(androidExecuted!.Result).Value).MediaSources);
            Assert.Equal(MediaProtocol.File, androidSource.Protocol);
            Assert.False(androidSource.IsRemote);
            Assert.Equal(MediaProtocol.Http, opened.MediaSource.Protocol);

            // Jellyfin Android TV: keeps direct upstream HTTP URL when stream recovery is explicitly disabled.
            var tvHttp = new DefaultHttpContext();
            tvHttp.Request.Headers["Authorization"] = "MediaBrowser Client=\"Jellyfin Android TV\", Device=\"Shield\", DeviceId=\"dev2\", Version=\"0.18.0\"";
            var tvCtx = BuildContext(tvHttp, "MediaInfo", "GetPostedPlaybackInfo", new Dictionary<string, object?> { ["itemId"] = movie.Id });
            ActionExecutedContext? tvExecuted = null;
            await filter.OnActionExecutionAsync(tvCtx, () =>
            {
                tvExecuted = new ActionExecutedContext(tvCtx, [], new object())
                {
                    Result = new OkObjectResult(new PlaybackInfoResponse { PlaySessionId = "tv-sess", MediaSources = [opened.MediaSource] })
                };
                return Task.FromResult(tvExecuted);
            });
            var tvSource = Assert.Single(Assert.IsType<PlaybackInfoResponse>(Assert.IsType<OkObjectResult>(tvExecuted!.Result).Value).MediaSources);
            Assert.Equal(MediaProtocol.Http, tvSource.Protocol);
            Assert.True(tvSource.IsRemote);
            Assert.Equal("https://cdn.example/direct.mkv", tvSource.Path);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task OpenLiveStream_SanitizesRelayedMediaSourceAndVideosBridgeRequiresSessionWhenUnauthenticated()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "mediarow-open-" + Guid.NewGuid().ToString("N") + ".strm");
        try
        {
            await File.WriteAllTextAsync(tempPath, $"{StrmMarker.Scheme}movie/tt9988776");
            var movie = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "OpenLiveStream Movie",
                Path = tempPath,
                ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt9988776" }
            };

            var config = new PluginConfiguration
            {
                Enabled = true,
                StreamProvider = StreamProvider.AIOStreams,
                AIOStreamsUrl = "https://addon.test/x",
                EnableStreamRecovery = true
            };
            using var env = CreateEnv(movie, config,
                new AIOStream
                {
                    Name = "[RD+] 1080p",
                    Url = "https://cdn.example/open.mkv",
                    BehaviorHints = new AIOBehaviorHints { Filename = "open.mkv", VideoSize = 3_000_000_000 }
                },
                probeContainer: "matroska");

            var candidates = (await env.Provider.GetMediaSources(movie, default)).ToArray();
            using var opened = await env.Provider.OpenMediaSource(candidates[0].OpenToken, [], default);

            var filter = new AioStreamsPlaybackFilter(env.Library, env.Provider, NullLogger<AioStreamsPlaybackFilter>.Instance, env.ItemCache);
            var openCtx = BuildContext(new DefaultHttpContext(), "MediaInfo", "OpenLiveStream", new Dictionary<string, object?>
            {
                ["playSessionId"] = "open-session-1"
            });
            ActionExecutedContext? openExecuted = null;
            await filter.OnActionExecutionAsync(openCtx, () =>
            {
                openExecuted = new ActionExecutedContext(openCtx, [], new object())
                {
                    Result = new OkObjectResult(new LiveStreamResponse(opened.MediaSource))
                };
                return Task.FromResult(openExecuted);
            });

            var liveResp = Assert.IsType<LiveStreamResponse>(Assert.IsType<OkObjectResult>(openExecuted!.Result).Value);
            Assert.NotSame(opened.MediaSource, liveResp.MediaSource);
            Assert.Equal(MediaProtocol.File, liveResp.MediaSource.Protocol);
            Assert.False(liveResp.MediaSource.IsRemote);
            Assert.Equal("open.mkv", liveResp.MediaSource.Path);
            Assert.Equal(MediaProtocol.Http, opened.MediaSource.Protocol);

            // Unauthenticated static video request without playSessionId must NOT attach another session's liveStreamId.
            var unauthNoSessionArgs = new Dictionary<string, object?>
            {
                ["itemId"] = movie.Id,
                ["static"] = true,
                ["mediaSourceId"] = candidates[0].Id,
                ["liveStreamId"] = null
            };
            var unauthCtx = BuildContext(new DefaultHttpContext(), "Videos", "GetVideoStreamByContainer", unauthNoSessionArgs);
            await filter.OnActionExecutionAsync(unauthCtx, () => Task.FromResult(new ActionExecutedContext(unauthCtx, [], new object())));
            Assert.Null(unauthNoSessionArgs["liveStreamId"]);

            // Authenticated static video request without playSessionId CAN fall back to (itemId, mediaSourceId).
            var authHttp = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, Guid.NewGuid().ToString("N"))], "TestAuth"))
            };
            var authNoSessionArgs = new Dictionary<string, object?>
            {
                ["itemId"] = movie.Id,
                ["static"] = true,
                ["mediaSourceId"] = candidates[0].Id,
                ["liveStreamId"] = null
            };
            var authCtx = BuildContext(authHttp, "Videos", "GetVideoStreamByContainer", authNoSessionArgs);
            await filter.OnActionExecutionAsync(authCtx, () => Task.FromResult(new ActionExecutedContext(authCtx, [], new object())));
            Assert.Equal(opened.MediaSource.LiveStreamId, authNoSessionArgs["liveStreamId"]);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private static ActionExecutingContext BuildContext(HttpContext http, string controller, string action, Dictionary<string, object?> args)
    {
        var actionContext = new ActionContext(
            http,
            new RouteData(),
            new ControllerActionDescriptor
            {
                ControllerName = controller,
                ActionName = action
            });
        return new ActionExecutingContext(actionContext, [], args, new object());
    }

    private static TestEnv CreateEnv(Movie movie, PluginConfiguration config, AIOStream stream, string probeContainer)
    {
        var previousPlugin = MediarowPlugin.Instance;
        var root = Path.Combine(Path.GetTempPath(), "mediarow-native-env-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var paths = AioStreamsPlaybackTests.Proxy<IApplicationPaths>.Create((_, _) => root);
        var serializer = AioStreamsPlaybackTests.Proxy<IXmlSerializer>.Create((_, _) => null);
        new TestPlugin(paths, serializer, config).SetConfig();

        var memory = new MemoryCache(new MemoryCacheOptions());
        var itemCache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var relay = new AioStreamsHttpRelay(memory, AioStreamsPlaybackTests.Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096"));
        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemById" when args?[0] is Guid id && id == movie.Id => movie,
            "GetItemById" => null,
            "UpdateItemAsync" => Task.CompletedTask,
            _ => throw new NotSupportedException(method.Name)
        });
        var encoder = AioStreamsPlaybackTests.Proxy<IMediaEncoder>.Create((_, _) => Task.FromResult(new MediaInfo
        {
            Container = probeContainer,
            RunTimeTicks = TimeSpan.FromMinutes(100).Ticks,
            MediaStreams =
            [
                new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "hevc", Width = 3840, Height = 2160 },
                new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "eac3", Channels = 6 },
                new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Codec = "subrip", IsDefault = true }
            ]
        }));
        var client = new SingleStreamAddon(stream);
        var provider = new ConfigurableProvider(client, library, encoder, memory, itemCache, relay, config);
        return new TestEnv(memory, itemCache, library, provider, previousPlugin, root);
    }

    private sealed class TestPlugin(IApplicationPaths paths, IXmlSerializer serializer, PluginConfiguration config)
        : MediarowPlugin(paths, serializer, NullLogger<MediarowPlugin>.Instance)
    {
        public void SetConfig() => Configuration = config;
    }

    private sealed class TestEnv(
        MemoryCache memory,
        DynamicItemCache itemCache,
        ILibraryManager library,
        DynamicAioStreamsMediaSourceProvider provider,
        MediarowPlugin? previousPlugin,
        string root) : IDisposable
    {
        public DynamicItemCache ItemCache { get; } = itemCache;
        public ILibraryManager Library { get; } = library;
        public DynamicAioStreamsMediaSourceProvider Provider { get; } = provider;

        public void Dispose()
        {
            typeof(MediarowPlugin).GetProperty(nameof(MediarowPlugin.Instance))!.SetValue(null, previousPlugin);
            memory.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class FakePlaybackInfoDto
    {
        public string? MediaSourceId { get; set; }
        public string? LiveStreamId { get; set; }
        public bool? AutoOpenLiveStream { get; set; }
    }

    private sealed class ConfigurableProvider(
        IAIOStreamsClient client,
        ILibraryManager library,
        IMediaEncoder encoder,
        IMemoryCache cache,
        DynamicItemCache itemCache,
        AioStreamsHttpRelay relay,
        PluginConfiguration config)
        : DynamicAioStreamsMediaSourceProvider(
            client, library, encoder, cache, NullLogger<DynamicAioStreamsMediaSourceProvider>.Instance, itemCache, relay)
    {
        protected override PluginConfiguration Config => config;
    }

    private sealed class SingleStreamAddon(AIOStream stream) : IAIOStreamsClient
    {
        public bool IsConfigured => true;
        public void InvalidateStreams(string imdbId, int? season = null, int? episode = null) { }

        public Task<AIOStreamsResponse?> GetMovieStreamsAsync(string imdbId, CancellationToken cancellationToken = default) =>
            Task.FromResult<AIOStreamsResponse?>(new AIOStreamsResponse { Streams = [stream] });

        public Task<AIOStreamsResponse?> GetEpisodeStreamsAsync(string imdbId, int season, int episode, CancellationToken cancellationToken = default) =>
            GetMovieStreamsAsync(imdbId, cancellationToken);
    }
}
