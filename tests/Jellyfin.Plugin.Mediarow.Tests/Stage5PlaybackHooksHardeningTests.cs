using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Claims;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class Stage5PlaybackHooksHardeningTests
{
    [Fact]
    public async Task LanguagePreferenceFilter_MirrorsResolvedTrackIndicesOntoPlaybackInfoDto()
    {
        var user = new User("viewer", "test", "test") { Id = Guid.NewGuid() };
        user.SetPermission(PermissionKind.EnableAllFolders, true);
        var movie = new VisibleMovie { Id = Guid.NewGuid(), Name = "Film" };
        var streams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Audio, Index = 1, Language = "eng", IsDefault = true },
            new() { Type = MediaStreamType.Audio, Index = 2, Language = "jpn" },
            new() { Type = MediaStreamType.Subtitle, Index = 3, Language = "eng" }
        };
        var source = new MediaSourceInfo
        {
            Id = movie.Id.ToString("N"),
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = streams
        };

        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, _) => method.Name switch
        {
            "GetItemById" => movie,
            "GetVirtualFolders" => new List<VirtualFolderInfo>(),
            _ => null
        });
        var users = AioStreamsPlaybackTests.Proxy<IUserManager>.Create((method, _) =>
            method.Name == "GetUserById" ? user : null);
        var media = AioStreamsPlaybackTests.Proxy<IMediaSourceManager>.Create((method, _) =>
            method.Name == "GetStaticMediaSources" ? new List<MediaSourceInfo> { source } : throw new NotSupportedException(method.Name));

        var config = new PluginConfiguration
        {
            Enabled = true,
            UserLanguagePreferences =
            [
                new UserLanguagePreference
                {
                    UserId = user.Id.ToString("N"),
                    AudioLanguages = ["jpn"],
                    SubtitleLanguages = ["eng"],
                    SubtitleMode = SubtitleMode.Always
                }
            ]
        };

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var localization = AioStreamsPlaybackTests.Proxy<ILocalizationManager>.Create((_, _) => new ParentalRatingScore(10, null));
        var guard = new UserPermissionGuard(users, library, localization, cache, memory);
        var filter = new LanguagePreferenceFilter(library, users, media, null!, memory, NullLogger<LanguagePreferenceFilter>.Instance, guard)
        {
            Config = config,
            SaveConfiguration = () => { }
        };

        var dto = new FakePlaybackInfoDto { AudioStreamIndex = 1, SubtitleStreamIndex = -1 };
        var args = new Dictionary<string, object?> { ["itemId"] = movie.Id, ["playbackInfoDto"] = dto };
        var ctx = BuildContext("MediaInfo", "GetPostedPlaybackInfo", args, user.Id);

        await filter.OnActionExecutionAsync(ctx, () =>
            Task.FromResult(new ActionExecutedContext(ctx, [], new object()) { Result = new OkObjectResult(new PlaybackInfoResponse()) }));

        Assert.Equal(2, args["audioStreamIndex"]);
        Assert.Equal(3, args["subtitleStreamIndex"]);
        Assert.Equal(2, dto.AudioStreamIndex);
        Assert.Equal(3, dto.SubtitleStreamIndex);
        Assert.Equal(source.Id, dto.MediaSourceId);
    }

    [Fact]
    public async Task LanguagePlaybackStartConsumer_RefreshesLiveSessionAndSkipsRedundantCommand()
    {
        var user = new User("viewer", "test", "test") { Id = Guid.NewGuid() };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Film" };
        var sentCommands = new List<GeneralCommand>();
        SessionInfo? liveSession = null;

        var sessions = AioStreamsPlaybackTests.Proxy<ISessionManager>.Create((method, args) =>
        {
            if (method.Name == "get_Sessions")
            {
                return liveSession == null ? Array.Empty<SessionInfo>() : new[] { liveSession };
            }

            if (method.Name == "SendGeneralCommand")
            {
                sentCommands.Add((GeneralCommand)args![2]!);
                return Task.CompletedTask;
            }

            return null;
        });

        var staleSession = new SessionInfo(sessions, NullLogger.Instance)
        {
            Id = "sess-1",
            NowPlayingItem = new BaseItemDto { Id = movie.Id },
            PlayState = new PlayerStateInfo { AudioStreamIndex = 1, SubtitleStreamIndex = -1 },
            Capabilities = new ClientCapabilities
            {
                SupportedCommands = [GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex]
            }
        };

        // Live session already switched to preferred audio track 2 during PlayerInitDelay (e.g., manual pick or Language Failover).
        liveSession = new SessionInfo(sessions, NullLogger.Instance)
        {
            Id = "sess-1",
            NowPlayingItem = new BaseItemDto { Id = movie.Id },
            PlayState = new PlayerStateInfo { AudioStreamIndex = 2, SubtitleStreamIndex = -1 },
            Capabilities = staleSession.Capabilities
        };

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var config = new PluginConfiguration { Enabled = true, CorrectTracksAfterPlaybackStart = true };
        memory.Set(TrackDecision.CacheKey(user.Id, movie.Id, config.PlaybackLanguageScope),
            new TrackDecision(2, -1, false, false), TimeSpan.FromMinutes(15));

        var consumer = new LanguagePlaybackStartConsumer(memory, sessions, null!, NullLogger<LanguagePlaybackStartConsumer>.Instance)
        {
            Config = config,
            PlayerInitDelay = TimeSpan.Zero,
            BetweenCommandsDelay = TimeSpan.Zero
        };

        await consumer.CorrectAsync(new PlaybackStartEventArgs { Item = movie, Users = [user], Session = staleSession }, config);

        Assert.Empty(sentCommands);
    }

    [Fact]
    public async Task PrefetchNextEpisodeStreams_WarmsEpisodePlusOneOnEpisodeStart()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mediarow-stage5-next-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var ep1Path = Path.Combine(tempDir, "s01e01.strm");
            var ep2Path = Path.Combine(tempDir, "s01e02.strm");
            await File.WriteAllTextAsync(ep1Path, $"{StrmMarker.Scheme}tv/tt1234567/1/1");
            await File.WriteAllTextAsync(ep2Path, $"{StrmMarker.Scheme}tv/tt1234567/1/2");

            var series = new Series { Id = Guid.NewGuid(), Name = "Show", ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1234567" } };
            var ep1 = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1, Path = ep1Path };
            var ep2 = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 2, Path = ep2Path };

            var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) =>
            {
                if (method.Name == "GetItemById")
                {
                    var id = (Guid)args![0]!;
                    return id == series.Id ? series : id == ep1.Id ? ep1 : id == ep2.Id ? ep2 : null;
                }

                if (method.Name == "GetItemsResult")
                {
                    return new QueryResult<BaseItem>([ep1, ep2]);
                }

                return null;
            });

            var fetched = new TaskCompletionSource<(string Imdb, int Season, int Episode)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var addon = new RecordingAddon(fetched);
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var itemCache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
            var relay = new AioStreamsHttpRelay(memory, AioStreamsPlaybackTests.Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096"));
            var provider = new TestAioProvider(addon, library, memory, itemCache, relay);
            var sessions = AioStreamsPlaybackTests.Proxy<ISessionManager>.Create((_, _) => null);
            var consumer = new LanguagePlaybackStartConsumer(memory, sessions, null!, NullLogger<LanguagePlaybackStartConsumer>.Instance, provider)
            {
                Config = new PluginConfiguration { Enabled = true, CorrectTracksAfterPlaybackStart = false }
            };

            await consumer.OnEvent(new PlaybackStartEventArgs { Item = ep1 });
            var prefetched = await fetched.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(("tt1234567", 1, 2), prefetched);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SkipSegmentFilter_OnlySetsHasSegmentsWhenSeriesHasSupportedProviderIds()
    {
        var seriesWithoutIds = new Series { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string>() };
        var epWithoutIds = new Episode { Id = Guid.NewGuid(), SeriesId = seriesWithoutIds.Id, ParentIndexNumber = 1, IndexNumber = 1 };
        var seriesWithImdb = new Series { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt7654321" } };
        var epWithImdb = new Episode { Id = Guid.NewGuid(), SeriesId = seriesWithImdb.Id, ParentIndexNumber = 1, IndexNumber = 1 };

        var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name != "GetItemById") return null;
            var id = (Guid)args![0]!;
            if (id == seriesWithoutIds.Id) return seriesWithoutIds;
            if (id == epWithoutIds.Id) return epWithoutIds;
            if (id == seriesWithImdb.Id) return seriesWithImdb;
            if (id == epWithImdb.Id) return epWithImdb;
            return null;
        });

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var itemCache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var skipService = new SkipSegmentService(null!, memory, null, NullLogger<SkipSegmentService>.Instance);
        var filter = new SkipSegmentFilter(library, skipService, itemCache)
        {
            Config = new PluginConfiguration { Enabled = true, EnableOnlineSkipSegments = true }
        };

        var noIdPlayback = new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = "s1", HasSegments = false }] };
        var noIdCtx = BuildContext("MediaInfo", "GetPostedPlaybackInfo", new Dictionary<string, object?> { ["itemId"] = epWithoutIds.Id }, Guid.NewGuid());
        await filter.OnActionExecutionAsync(noIdCtx, () =>
            Task.FromResult(new ActionExecutedContext(noIdCtx, [], new object()) { Result = new OkObjectResult(noIdPlayback) }));
        Assert.False(noIdPlayback.MediaSources[0].HasSegments);

        var imdbPlayback = new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = "s2", HasSegments = false }] };
        var imdbCtx = BuildContext("MediaInfo", "GetPostedPlaybackInfo", new Dictionary<string, object?> { ["itemId"] = epWithImdb.Id }, Guid.NewGuid());
        await filter.OnActionExecutionAsync(imdbCtx, () =>
            Task.FromResult(new ActionExecutedContext(imdbCtx, [], new object()) { Result = new OkObjectResult(imdbPlayback) }));
        Assert.True(imdbPlayback.MediaSources[0].HasSegments);
    }

    private static ActionExecutingContext BuildContext(string controller, string action, IDictionary<string, object?> args, Guid userId)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", userId.ToString("N"))], "Test"))
        };
        var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = action };
        var actionContext = new ActionContext(httpContext, new RouteData(), descriptor);
        return new ActionExecutingContext(actionContext, [], args, new object());
    }

    private sealed class FakePlaybackInfoDto
    {
        public string? MediaSourceId { get; set; }
        public int? AudioStreamIndex { get; set; }
        public int? SubtitleStreamIndex { get; set; }
    }

    private sealed class VisibleMovie : Movie
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class TestAioProvider(
        IAIOStreamsClient client,
        ILibraryManager library,
        IMemoryCache cache,
        DynamicItemCache itemCache,
        AioStreamsHttpRelay relay)
        : DynamicAioStreamsMediaSourceProvider(
            client, library, null!, cache, NullLogger<DynamicAioStreamsMediaSourceProvider>.Instance, itemCache, relay)
    {
        protected override PluginConfiguration Config { get; } = new()
        {
            StreamProvider = StreamProvider.AIOStreams,
            AIOStreamsUrl = "https://addon.test/x"
        };
    }

    private sealed class RecordingAddon(TaskCompletionSource<(string, int, int)> fetched) : IAIOStreamsClient
    {
        public bool IsConfigured => true;
        public void InvalidateStreams(string imdbId, int? season = null, int? episode = null) { }
        public Task<AIOStreamsResponse?> GetMovieStreamsAsync(string imdbId, CancellationToken cancellationToken = default)
            => Task.FromResult<AIOStreamsResponse?>(new AIOStreamsResponse { Streams = [] });
        public Task<AIOStreamsResponse?> GetEpisodeStreamsAsync(string imdbId, int season, int episode, CancellationToken cancellationToken = default)
        {
            fetched.TrySetResult((imdbId, season, episode));
            return Task.FromResult<AIOStreamsResponse?>(new AIOStreamsResponse { Streams = [] });
        }
    }
}
