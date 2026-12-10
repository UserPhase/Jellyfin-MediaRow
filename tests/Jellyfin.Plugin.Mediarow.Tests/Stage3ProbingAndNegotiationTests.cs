using System.Net;
using System.Text;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class Stage3ProbingAndNegotiationTests
{
    [Theory]
    [InlineData("https://cdn.example/movie.mp4?ref=fallback.m3u8", null, "mp4")]
    [InlineData("https://cdn.example/stream?next=foo.m3u8", "Film.2024.mkv", "mkv")]
    [InlineData("https://cdn.example/live/master.m3u8?quality=1080", "Film.2024.mkv", "hls")]
    [InlineData("https://cdn.example/hls/index.m3u8/segment", null, "hls")]
    public void DetectContainer_ChecksPathOnlyForM3u8(string url, string? filename, string expected)
    {
        Assert.Equal(expected, StreamContainerHelper.DetectContainer(url, filename));
    }

    [Fact]
    public async Task OpenMediaSource_LazyRegistersRelayPreservesContainerSetsDefaultSubtitleAndDoesNotBlockOnRuntimeUpdate()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "mediarow-stage3-" + Guid.NewGuid().ToString("N") + ".strm");
        try
        {
            await File.WriteAllTextAsync(tempPath, $"{StrmMarker.Scheme}movie/tt1234567");
            var movie = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Test Movie",
                Path = tempPath,
                RunTimeTicks = TimeSpan.FromMinutes(100).Ticks,
                ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1234567" }
            };

            var slowUpdateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, _) =>
            {
                if (method.Name == "GetItemById") return movie;
                if (method.Name == "UpdateItemAsync")
                {
                    updateStarted.TrySetResult();
                    return slowUpdateGate.Task;
                }

                throw new NotSupportedException(method.Name);
            });

            var encoder = AioStreamsPlaybackTests.Proxy<IMediaEncoder>.Create((_, _) => Task.FromResult(new MediaInfo
            {
                Container = "", // Empty container from ffprobe must NOT erase detected "mp4".
                RunTimeTicks = TimeSpan.FromMinutes(101).Ticks,
                MediaStreams =
                [
                    new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264" },
                    new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac" },
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Codec = "subrip", IsDefault = false },
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 3, Codec = "subrip", IsDefault = true }
                ]
            }));

            using var memory = new MemoryCache(new MemoryCacheOptions());
            var client = new MultiCandidateAddon(10);
            var itemCache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
            var relay = new AioStreamsHttpRelay(memory, AioStreamsPlaybackTests.Proxy<MediaBrowser.Controller.IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096"));
            var provider = new TestProvider(client, library, encoder, memory, itemCache, relay);

            // Listing 10 candidates must NOT eagerly register 10 relay tickets in IMemoryCache.
            var listed = (await provider.GetMediaSources(movie, CancellationToken.None)).ToArray();
            Assert.Equal(10, listed.Length);
            Assert.DoesNotContain(memory.Keys.OfType<string>(), key => key.StartsWith("aio-relay:", StringComparison.Ordinal));

            // Opening 1 source must NOT block on slowUpdateGate, preserves "mp4", sets DefaultSubtitleStreamIndex = 3,
            // and registers only that single relay ticket.
            using var opened = await provider.OpenMediaSource(listed[0].OpenToken, [], CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(updateStarted.Task.IsCompletedSuccessfully);
            Assert.Equal("mp4", opened.MediaSource.Container);
            Assert.Equal(3, opened.MediaSource.DefaultSubtitleStreamIndex);
            Assert.StartsWith("http://127.0.0.1:8096/Mediarow/AIOStreams/Source/", opened.MediaSource.Path);
            Assert.False(opened.MediaSource.SupportsDirectPlay);
            Assert.Single(memory.Keys.OfType<string>().Where(key => key.StartsWith("aio-relay:", StringComparison.Ordinal)));

            await opened.Close();
            slowUpdateGate.SetResult();
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task HlsProbeService_BlocksSsrfTargetsAndResolvesVariantUrlsWithQuerySlashes()
    {
        var requested = new List<string>();
        using var handler = new StubHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            requested.Add(url);
            if (request.Method == HttpMethod.Head)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(string.Empty, Encoding.UTF8, "application/vnd.apple.mpegurl")
                });
            }

            if (url.Contains("master.m3u8", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000\nvariants/1080p.m3u8\n")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("#EXTM3U\n#EXTINF:10.0,\nseg1.ts\n#EXTINF:15.5,\nseg2.ts\n#EXT-X-ENDLIST\n")
            });
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new HlsProbeService(new StubClientFactory(handler), cache, NullLogger<HlsProbeService>.Instance);

        // Private/metadata SSRF addresses must be blocked before hitting the HttpMessageHandler.
        Assert.Null(await service.GetHlsDurationTicksAsync("http://169.254.169.254/latest/meta-data/master.m3u8"));
        Assert.Null(await service.GetHlsDurationTicksAsync("http://127.0.0.1:8096/master.m3u8"));
        Assert.Empty(requested);

        // Master URL with '/' inside query string must resolve relative variant against path, not query.
        var ticks = await service.GetHlsDurationTicksAsync("https://cdn.example/streams/master.m3u8?path=/a/b/c");
        Assert.Equal((long)(25.5 * TimeSpan.TicksPerSecond), ticks);
        Assert.Contains("https://cdn.example/streams/variants/1080p.m3u8", requested);
    }

    private sealed class TestProvider(
        IAIOStreamsClient client,
        ILibraryManager library,
        IMediaEncoder encoder,
        IMemoryCache cache,
        DynamicItemCache itemCache,
        AioStreamsHttpRelay relay)
        : DynamicAioStreamsMediaSourceProvider(
            client, library, encoder, cache, NullLogger<DynamicAioStreamsMediaSourceProvider>.Instance, itemCache, relay)
    {
        protected override PluginConfiguration Config { get; } = new()
        {
            StreamProvider = StreamProvider.AIOStreams,
            AIOStreamsUrl = "https://addon.test/x",
            EnableStreamRecovery = true
        };
    }

    private sealed class MultiCandidateAddon(int count) : IAIOStreamsClient
    {
        public bool IsConfigured => true;
        public void InvalidateStreams(string imdbId, int? season = null, int? episode = null) { }

        public Task<AIOStreamsResponse?> GetMovieStreamsAsync(string imdbId, CancellationToken cancellationToken = default)
        {
            var streams = Enumerable.Range(0, count).Select(i => new AIOStream
            {
                Name = $"[CDN] 1080p #{i}",
                Url = $"https://cdn.example/movie-{i}.mp4",
                BehaviorHints = new AIOBehaviorHints { Filename = $"movie-{i}.mp4", VideoSize = 1_000_000 + i }
            }).ToList();
            return Task.FromResult<AIOStreamsResponse?>(new AIOStreamsResponse { Streams = streams });
        }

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
