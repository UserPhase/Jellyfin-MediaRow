using System.Net;
using System.Text;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.ScheduledTasks;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class PrivacyRedirectAndDefaultsHardeningTests
{
    [Fact]
    public void PluginConfiguration_DefaultsPrivacyAndCrossPlatformPathsSafely()
    {
        var config = new PluginConfiguration();

        Assert.False(config.EnableOnlineSkipSegments);
        Assert.False(config.UseJellyfinOpenSubtitlesCredentials);
        Assert.Equal(string.Empty, config.SubtitleCachePath);
        Assert.Equal(string.Empty, config.PersistentLibraryPath);
        Assert.Equal(string.Empty, config.GetPersistencePath("movies"));
        Assert.Equal(string.Empty, config.GetPersistencePath("tv"));
        Assert.Equal(string.Empty, config.GetPersistencePath("anime"));
    }

    [Fact]
    public async Task SkipSegmentService_RejectsOversizedJsonPayloadCleanly()
    {
        var calls = 0;
        var oversized = "{\"intro\":[{\"start_ms\":1000,\"end_ms\":2000}],\"pad\":\"" + new string('a', SkipSegmentService.MaxResponseBytes + 1024) + "\"}";
        using var handler = new StubHandler(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(oversized, Encoding.UTF8, "application/json")
            });
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new SkipSegmentService(
            new StubClientFactory(handler),
            cache,
            null,
            NullLogger<SkipSegmentService>.Instance);

        var result = await service.GetSegmentsAsync(
            new SkipSegmentRequest(null, "42", null, null, 1, 1, TimeSpan.FromMinutes(24).Ticks),
            CancellationToken.None);

        Assert.Empty(result);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("sub", true)]
    [InlineData("eng-dub_2", true)]
    [InlineData("", false)]
    [InlineData("sub&token=leaked", false)]
    [InlineData("../admin", false)]
    [InlineData("sub@evil.example", false)]
    [InlineData("sub\r\nX-Injected: 1", false)]
    public void StreamController_AudioTrackValidationRejectsUnsafeValues(string audio, bool expected)
    {
        Assert.Equal(expected, StreamController.IsValidAudioTrack(audio));
    }

    [Fact]
    public void StreamController_RedirectValidationEnforcesAbsoluteHttpOriginAndBlocksInjection()
    {
        const string template = "https://streams.example/play/{imdb}/{audio}?title={title}";
        var validUrl = "https://streams.example/play/tt1234567/sub?title=Movie%20Name";

        Assert.True(StreamController.TryValidateRedirectUrl(template, validUrl, out var redirectUri));
        Assert.Equal(validUrl, redirectUri.AbsoluteUri);

        // Reject cross-origin, non-http(s), UserInfo, relative, CRLF, and placeholder-controlled authority.
        Assert.False(StreamController.TryValidateRedirectUrl(template, "https://evil.example/play/tt1234567/sub", out _));
        Assert.False(StreamController.TryValidateRedirectUrl("//evil.example/{imdb}", "//evil.example/tt1234567", out _));
        Assert.False(StreamController.TryValidateRedirectUrl("javascript:alert(1)", "javascript:alert(1)", out _));
        Assert.False(StreamController.TryValidateRedirectUrl("/local/{imdb}", "/local/tt1234567", out _));
        Assert.False(StreamController.TryValidateRedirectUrl("https://user:pass@streams.example/{imdb}", "https://user:pass@streams.example/tt1234567", out _));
        Assert.False(StreamController.TryValidateRedirectUrl("https://{imdb}.example/watch", "https://tt1234567.example/watch", out _));
        Assert.False(StreamController.TryValidateRedirectUrl(template, validUrl + "\r\nX-Test: 1", out _));
    }

    [Fact]
    public void BoundedImageCache_EnforcesByteSizeLimitAndCompactsExpiredEntries()
    {
        using var imageCache = new BoundedImageCache(maxTotalBytes: 2048, maxEntryBytes: 1024);

        Assert.False(imageCache.Set("too-big", new byte[1025], "image/jpeg", TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)));
        Assert.True(imageCache.Set("a", new byte[1024], "image/jpeg", TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)));
        Assert.True(imageCache.Set("b", new byte[1024], "image/jpeg", TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)));
        Assert.True(imageCache.Set("c", new byte[1024], "image/jpeg", TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)));

        // Over-limit insertion triggers eviction so total cached entries cannot keep all 3 x 1024 bytes under a 2048-byte cap.
        Assert.True(imageCache.Count <= 2);
    }

    [Fact]
    public void CacheCleanupTask_CoversExpandedMetadataPrefixesAndPreservesRelayTickets()
    {
        Assert.True(CacheCleanupTask.IsMetadataKey("dynamic-image:https://img.example/a.jpg"));
        Assert.True(CacheCleanupTask.IsMetadataKey("mediarow-skip:tt1:42:::1:1"));
        Assert.True(CacheCleanupTask.IsMetadataKey("hls_duration:abc"));
        Assert.True(CacheCleanupTask.IsMetadataKey("opensubtitles:123"));
        Assert.True(CacheCleanupTask.IsMetadataKey("stremio:manifest"));
        Assert.True(CacheCleanupTask.IsMetadataKey("tmdb:123"));
        Assert.True(CacheCleanupTask.IsMetadataKey("tvdb:456"));
        Assert.True(CacheCleanupTask.IsMetadataKey("aiostreams:abc"));
        Assert.True(CacheCleanupTask.IsMetadataKey("dynamic_subtitles:abc"));
        Assert.True(CacheCleanupTask.IsMetadataKey("dynamic_logo:abc"));
        Assert.True(CacheCleanupTask.IsMetadataKey("mediasource_to_episode:abc"));

        Assert.False(CacheCleanupTask.IsMetadataKey("aio-relay:ticket123"));
        Assert.False(CacheCleanupTask.IsMetadataKey("aio-relay-id:id123"));
        Assert.False(CacheCleanupTask.IsMetadataKey("aio-probe:key123"));
    }

    [Fact]
    public void SubtitleService_PruneCacheDeletesExpiredAndExcessOldestFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mediarow-sub-prune-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var oldFile = Path.Combine(tempDir, "old_en.vtt");
            var midFile = Path.Combine(tempDir, "mid_en.vtt");
            var newFile = Path.Combine(tempDir, "new_en.vtt");

            File.WriteAllText(oldFile, new string('x', 500));
            File.WriteAllText(midFile, new string('y', 500));
            File.WriteAllText(newFile, new string('z', 500));

            var now = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(oldFile, now.AddDays(-40));
            File.SetLastWriteTimeUtc(midFile, now.AddDays(-5));
            File.SetLastWriteTimeUtc(newFile, now.AddDays(-1));

            var appPaths = AioStreamsPlaybackTests.Proxy<IApplicationPaths>.Create((method, _) =>
                method.Name == "get_CachePath" ? tempDir : tempDir);
            var service = new TestSubtitleService(tempDir, appPaths);

            var deleted = service.PruneCache(maxAge: TimeSpan.FromDays(30), maxTotalBytes: 600, utcNow: now);

            Assert.Equal(2, deleted);
            Assert.False(File.Exists(oldFile));
            Assert.False(File.Exists(midFile));
            Assert.True(File.Exists(newFile));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LanguageTrackChangeConsumer_PrunesStaleSessionsWithoutStopEvent()
    {
        LanguageTrackChangeConsumer.ClearTrackedSessions();
        try
        {
            var startTime = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
            var clock = new AdjustableTimeProvider(startTime);
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var userId = Guid.NewGuid();
            var config = new PluginConfiguration
            {
                Enabled = true,
                UserLanguagePreferences =
                [
                    new UserLanguagePreference { UserId = userId.ToString("N"), RememberSeriesChoices = true }
                ]
            };

            var consumer = new LanguageTrackChangeConsumer(memory, null!, NullLogger<LanguageTrackChangeConsumer>.Instance)
            {
                Config = config,
                Clock = clock,
                SaveConfiguration = () => { }
            };

            var episode = new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid(), SeriesName = "Test Show" };
            var user = new Jellyfin.Database.Implementations.Entities.User("alice", "default", "default") { Id = userId };
            var sessions = AioStreamsPlaybackTests.Proxy<MediaBrowser.Controller.Session.ISessionManager>.Create((_, _) => null);
            var session = new MediaBrowser.Controller.Session.SessionInfo(sessions, NullLogger.Instance)
            {
                Id = "abrupt-disconnect-session",
                PlayState = new MediaBrowser.Model.Session.PlayerStateInfo { AudioStreamIndex = 1, SubtitleStreamIndex = 2 }
            };

            await consumer.OnEvent(new MediaBrowser.Controller.Library.PlaybackProgressEventArgs
            {
                Item = episode,
                Session = session,
                Users = [user]
            });

            Assert.Equal(1, LanguageTrackChangeConsumer.TrackedSessionCount);
            Assert.Equal(0, LanguageTrackChangeConsumer.PruneStaleSessions(startTime.AddHours(12)));
            Assert.Equal(1, LanguageTrackChangeConsumer.PruneStaleSessions(startTime.AddHours(25)));
            Assert.Equal(0, LanguageTrackChangeConsumer.TrackedSessionCount);
        }
        finally
        {
            LanguageTrackChangeConsumer.ClearTrackedSessions();
        }
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class TestSubtitleService(string cachePath, IApplicationPaths appPaths)
        : SubtitleService(null!, null!, NullLogger<SubtitleService>.Instance, appPaths)
    {
        protected override PluginConfiguration Config => new() { SubtitleCachePath = cachePath };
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
