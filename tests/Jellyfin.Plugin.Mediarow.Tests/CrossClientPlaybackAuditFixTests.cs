using System.Net;
using System.Security.Claims;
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
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class CrossClientPlaybackAuditFixTests
{
    [Fact]
    public async Task Videos_WithExistingLiveStreamId_RemapsVirtualItemIdAndCanonicalizesMediaSourceId()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "mediarow-cc1-" + Guid.NewGuid().ToString("N") + ".strm");
        try
        {
            await File.WriteAllTextAsync(tempPath, $"{StrmMarker.Scheme}movie/tt4455667");
            var nativeMovie = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Virtual Direct Play Movie",
                Path = tempPath,
                ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt4455667", ["Tmdb"] = "55555" }
            };
            var virtualMovieId = Guid.NewGuid();
            var config = new PluginConfiguration
            {
                Enabled = true,
                StreamProvider = StreamProvider.AIOStreams,
                AIOStreamsUrl = "https://addon.test/x",
                EnableStreamRecovery = true
            };

            using var env = CreateEnv(nativeMovie, config);
            var candidates = (await env.Provider.GetMediaSources(nativeMovie, default)).ToArray();
            using var opened = await env.Provider.OpenMediaSource(candidates[0].OpenToken, [], default);
            var playSessionId = Guid.NewGuid().ToString("N");
            env.Provider.BindPlaySession(opened.MediaSource.LiveStreamId, playSessionId, virtualMovieId, nativeMovie.Id);

            var filter = new AioStreamsPlaybackFilter(env.Library, env.Provider, NullLogger<AioStreamsPlaybackFilter>.Instance, env.ItemCache);

            // Client skipped GetItem, holds virtualMovieId, and sends liveStreamId + uppercase mediaSourceId.
            var videoArgs = new Dictionary<string, object?>
            {
                ["itemId"] = virtualMovieId,
                ["static"] = true,
                ["liveStreamId"] = opened.MediaSource.LiveStreamId,
                ["mediaSourceId"] = candidates[0].Id.ToUpperInvariant()
            };
            var videoCtx = BuildContext(new DefaultHttpContext(), "Videos", "GetVideoStreamByContainer", videoArgs);
            await filter.OnActionExecutionAsync(videoCtx, () => Task.FromResult(new ActionExecutedContext(videoCtx, [], new object())));

            Assert.Equal(nativeMovie.Id, videoArgs["itemId"]);
            Assert.Equal(candidates[0].Id, videoArgs["mediaSourceId"]);

            // Unrelated itemId must NOT be rewritten even if the caller passes an active liveStreamId.
            var unrelatedId = Guid.NewGuid();
            var unrelatedArgs = new Dictionary<string, object?>
            {
                ["itemId"] = unrelatedId,
                ["static"] = true,
                ["liveStreamId"] = opened.MediaSource.LiveStreamId,
                ["mediaSourceId"] = candidates[0].Id.ToUpperInvariant()
            };
            var unrelatedCtx = BuildContext(new DefaultHttpContext(), "Videos", "GetVideoStream", unrelatedArgs);
            await filter.OnActionExecutionAsync(unrelatedCtx, () => Task.FromResult(new ActionExecutedContext(unrelatedCtx, [], new object())));

            Assert.Equal(unrelatedId, unrelatedArgs["itemId"]);
            Assert.Equal(candidates[0].Id.ToUpperInvariant(), unrelatedArgs["mediaSourceId"]);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task LanguagePreferenceFilter_SkipsAioStreamsProbeOnGetPlaybackInfo_AndConsumerIgnoresMismatchedMediaSourceId()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "mediarow-cc2-" + Guid.NewGuid().ToString("N") + ".strm");
        try
        {
            await File.WriteAllTextAsync(tempPath, $"{StrmMarker.Scheme}movie/tt7788990");
            var movie = new VisibleMovie
            {
                Id = Guid.NewGuid(),
                Name = "Two-Step Native Movie",
                Path = tempPath,
                OriginalLanguage = "ja",
                ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt7788990" }
            };
            var user = new User("viewer", "default", "default");
            var config = new PluginConfiguration
            {
                Enabled = true,
                StreamProvider = StreamProvider.AIOStreams,
                AIOStreamsUrl = "https://addon.test/x",
                CorrectTracksAfterPlaybackStart = true,
                PlaybackLanguageScope = PlaybackLanguageScope.PerUser,
                UserLanguagePreferences =
                [
                    new UserLanguagePreference
                    {
                        UserId = user.Id.ToString("N"),
                        Enabled = true,
                        PreferOriginalAudio = true,
                        AudioLanguages = ["ja"],
                        SubtitleLanguages = ["en"],
                        SubtitleMode = SubtitleMode.WhenNeeded
                    }
                ]
            };

            var probeCalls = 0;
            using var env = CreateEnv(movie, config, onProbe: () => Interlocked.Increment(ref probeCalls));
            var candidates = (await env.Provider.GetMediaSources(movie, default)).ToArray();
            var userManager = AioStreamsPlaybackTests.Proxy<IUserManager>.Create((method, args) => method.Name switch
            {
                "GetUserById" when args?[0] is Guid id && id == user.Id => user,
                _ => null
            });
            var localization = AioStreamsPlaybackTests.Proxy<ILocalizationManager>.Create((_, _) => null);
            var guard = new UserPermissionGuard(userManager, env.Library, localization, env.ItemCache, env.Memory);
            var mediaSourceManager = AioStreamsPlaybackTests.Proxy<IMediaSourceManager>.Create((method, _) => method.Name switch
            {
                "SetDefaultAudioAndSubtitleStreamIndices" => null,
                "GetMediaStreams" => new List<MediaStream>(),
                _ => throw new NotSupportedException(method.Name)
            });

            var filter = new LanguagePreferenceFilter(
                env.Library,
                userManager,
                mediaSourceManager,
                env.Provider,
                env.Memory,
                NullLogger<LanguagePreferenceFilter>.Instance,
                guard)
            {
                Config = config,
                SaveConfiguration = () => { }
            };

            var authPrincipal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, user.Id.ToString("N"))], "TestAuth"));

            // 1. GET /Items/{id}/PlaybackInfo with AIOStreams candidates must NOT block on ffprobe or cache candidates[0]'s decision.
            var getHttp = new DefaultHttpContext { User = authPrincipal };
            getHttp.Items[LanguagePreferenceFilter.CandidatesKey] = candidates;
            var getArgs = new Dictionary<string, object?>
            {
                ["itemId"] = movie.Id,
                ["userId"] = user.Id,
                ["mediaSourceId"] = candidates[0].Id
            };
            var getCtx = BuildContext(getHttp, "MediaInfo", "GetPlaybackInfo", getArgs);
            await filter.OnActionExecutionAsync(getCtx, () =>
                Task.FromResult(new ActionExecutedContext(getCtx, [], new object()) { Result = new OkObjectResult(new PlaybackInfoResponse()) }));

            Assert.Equal(0, probeCalls);
            Assert.Null(env.Memory.Get<TrackDecision>(TrackDecision.CacheKey(user.Id, movie.Id, config.PlaybackLanguageScope)));

            // 2. POST /Items/{id}/PlaybackInfo caches TrackDecision tagged with MediaSourceId == candidates[0].Id.
            var postHttp = new DefaultHttpContext { User = authPrincipal };
            postHttp.Items[LanguagePreferenceFilter.CandidatesKey] = candidates;
            var postArgs = new Dictionary<string, object?>
            {
                ["itemId"] = movie.Id,
                ["userId"] = user.Id,
                ["mediaSourceId"] = candidates[0].Id
            };
            var postCtx = BuildContext(postHttp, "MediaInfo", "GetPostedPlaybackInfo", postArgs);
            await filter.OnActionExecutionAsync(postCtx, () =>
                Task.FromResult(new ActionExecutedContext(postCtx, [], new object()) { Result = new OkObjectResult(new PlaybackInfoResponse()) }));

            Assert.Equal(1, probeCalls);
            var cached = env.Memory.Get<TrackDecision>(TrackDecision.CacheKey(user.Id, movie.Id, config.PlaybackLanguageScope));
            Assert.NotNull(cached);
            Assert.Equal(candidates[0].Id, cached!.MediaSourceId);
            Assert.Equal(2, cached.AudioStreamIndex); // Japanese track

            // 3. LanguagePlaybackStartConsumer must NOT apply candidates[0]'s indices when playback actually starts with another source.
            var sentCommands = new List<GeneralCommand>();
            var session = new SessionInfo(null!, null!)
            {
                Id = "sess-1",
                Client = "Swiftfin",
                NowPlayingItem = new BaseItemDto { Id = movie.Id },
                PlayState = new PlayerStateInfo { AudioStreamIndex = 1, SubtitleStreamIndex = -1 },
                Capabilities = new ClientCapabilities
                {
                    SupportedCommands = [GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex]
                }
            };
            var sessionManager = AioStreamsPlaybackTests.Proxy<ISessionManager>.Create((method, args) => method.Name switch
            {
                "get_Sessions" => new[] { session },
                "SendGeneralCommand" => RecordCommand(sentCommands, (GeneralCommand)args![2]!),
                _ => throw new NotSupportedException(method.Name)
            });

            var consumer = new LanguagePlaybackStartConsumer(
                env.Memory,
                sessionManager,
                mediaSourceManager,
                NullLogger<LanguagePlaybackStartConsumer>.Instance)
            {
                PlayerInitDelay = TimeSpan.Zero,
                BetweenCommandsDelay = TimeSpan.Zero,
                Config = config
            };

            var differentSourceId = Guid.NewGuid().ToString("N");
            await consumer.CorrectAsync(new PlaybackStartEventArgs
            {
                Item = movie,
                MediaSourceId = differentSourceId,
                Session = session,
                Users = [user]
            }, config);
            Assert.Empty(sentCommands);

            // Matching MediaSourceId DOES apply the cached TrackDecision.
            await consumer.CorrectAsync(new PlaybackStartEventArgs
            {
                Item = movie,
                MediaSourceId = candidates[0].Id,
                Session = session,
                Users = [user]
            }, config);
            Assert.Contains(sentCommands, cmd => cmd.Name == GeneralCommandType.SetAudioStreamIndex && cmd.Arguments["Index"] == "2");
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task SkipSegmentFilter_OpenLiveStreamSetsHasSegments_AndGetItemSegmentsRemapsVirtualItemId()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "mediarow-cc3-" + Guid.NewGuid().ToString("N") + ".strm");
        try
        {
            await File.WriteAllTextAsync(tempPath, $"{StrmMarker.Scheme}movie/tt3344556");
            var nativeMovie = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Segment Movie",
                Path = tempPath,
                RunTimeTicks = TimeSpan.FromMinutes(100).Ticks,
                ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt3344556", ["Tmdb"] = "98765" }
            };
            var virtualMovieId = Guid.NewGuid();
            var config = new PluginConfiguration
            {
                Enabled = true,
                EnableOnlineSkipSegments = true,
                StreamProvider = StreamProvider.AIOStreams,
                AIOStreamsUrl = "https://addon.test/x",
                EnableStreamRecovery = true
            };

            using var env = CreateEnv(nativeMovie, config);
            var candidates = (await env.Provider.GetMediaSources(nativeMovie, default)).ToArray();
            using var opened = await env.Provider.OpenMediaSource(candidates[0].OpenToken, [], default);
            env.Provider.BindPlaySession(opened.MediaSource.LiveStreamId, "seg-session", virtualMovieId, nativeMovie.Id);

            // Also store the virtual movie in cache for the PersistenceService fallback after the stream closes.
            var virtualMovieDto = new BaseItemDto
            {
                Id = virtualMovieId,
                Name = nativeMovie.Name,
                Type = BaseItemKind.Movie,
                ProviderIds = new Dictionary<string, string>
                {
                    ["Mediarow"] = "virtual",
                    ["Imdb"] = "tt3344556",
                    ["Tmdb"] = "98765"
                }
            };
            env.ItemCache.StoreItem(virtualMovieDto);

            var httpFactory = new StaticJsonHttpClientFactory("""{"credits":{"start_ms":5700000,"end_ms":5990000}}""");
            var skipService = new SkipSegmentService(httpFactory, env.Memory, null, NullLogger<SkipSegmentService>.Instance);
            var persistence = new PersistenceService(
                env.Library,
                env.ItemCache,
                NullLogger<PersistenceService>.Instance);

            var filter = new SkipSegmentFilter(
                env.Library,
                skipService,
                env.ItemCache,
                NullLogger<SkipSegmentFilter>.Instance,
                store: null,
                persistenceService: persistence,
                nativeAioProvider: env.Provider)
            {
                Config = config
            };

            // 1. POST /LiveStreams/Open sets HasSegments = true on LiveStreamResponse.MediaSource.
            Assert.False(opened.MediaSource.HasSegments);
            var openCtx = BuildContext(new DefaultHttpContext(), "MediaInfo", "OpenLiveStream", new Dictionary<string, object?>());
            await filter.OnActionExecutionAsync(openCtx, () =>
                Task.FromResult(new ActionExecutedContext(openCtx, [], new object())
                {
                    Result = new OkObjectResult(new LiveStreamResponse(opened.MediaSource))
                }));
            Assert.True(opened.MediaSource.HasSegments);

            // 2. GET /MediaSegments/{virtualMovieId} while stream is active remaps via active stream handle.
            var segArgs1 = new Dictionary<string, object?> { ["itemId"] = virtualMovieId };
            var segCtx1 = BuildContext(new DefaultHttpContext(), "MediaSegments", "GetItemSegments", segArgs1);
            ActionExecutedContext? segExecuted1 = null;
            await filter.OnActionExecutionAsync(segCtx1, () =>
            {
                segExecuted1 = new ActionExecutedContext(segCtx1, [], new object())
                {
                    Result = new OkObjectResult(new QueryResult<MediaSegmentDto>(Array.Empty<MediaSegmentDto>()))
                };
                return Task.FromResult(segExecuted1);
            });
            Assert.Equal(nativeMovie.Id, segArgs1["itemId"]);
            var segResult1 = Assert.IsType<QueryResult<MediaSegmentDto>>(Assert.IsType<OkObjectResult>(segExecuted1!.Result).Value);
            var outro1 = Assert.Single(segResult1.Items);
            Assert.Equal(MediaSegmentType.Outro, outro1.Type);
            Assert.Equal(nativeMovie.Id, outro1.ItemId);

            // 3. Even after the live stream closes, GET /MediaSegments/{virtualMovieId} still remaps via PersistenceService.
            await opened.Close();
            var segArgs2 = new Dictionary<string, object?> { ["itemId"] = virtualMovieId };
            var segCtx2 = BuildContext(new DefaultHttpContext(), "MediaSegments", "GetItemSegments", segArgs2);
            ActionExecutedContext? segExecuted2 = null;
            await filter.OnActionExecutionAsync(segCtx2, () =>
            {
                segExecuted2 = new ActionExecutedContext(segCtx2, [], new object())
                {
                    Result = new OkObjectResult(new QueryResult<MediaSegmentDto>(Array.Empty<MediaSegmentDto>()))
                };
                return Task.FromResult(segExecuted2);
            });
            Assert.Equal(nativeMovie.Id, segArgs2["itemId"]);
            var segResult2 = Assert.IsType<QueryResult<MediaSegmentDto>>(Assert.IsType<OkObjectResult>(segExecuted2!.Result).Value);
            Assert.Single(segResult2.Items);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task TwoStepGetPlaybackInfo_ThenOpenLiveStream_PreservesColdVirtualOriginalItemIdAndRejectsSpoofing()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "mediarow-cc4-" + Guid.NewGuid().ToString("N") + ".strm");
        try
        {
            await File.WriteAllTextAsync(tempPath, $"{StrmMarker.Scheme}movie/tt6677889");
            var nativeMovie = new VisibleMovie
            {
                Id = Guid.NewGuid(),
                Name = "Two-Step Virtual Movie",
                Path = tempPath,
                ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt6677889", ["Tmdb"] = "77777" }
            };
            var virtualMovieId = Guid.NewGuid();
            var otherVirtualMovieId = Guid.NewGuid();
            var user = new User("viewer", "default", "default");
            user.SetPermission(PermissionKind.EnableAllFolders, true);
            var config = new PluginConfiguration
            {
                Enabled = true,
                EnablePersistence = true,
                StreamProvider = StreamProvider.AIOStreams,
                AIOStreamsUrl = "https://addon.test/x",
                EnableStreamRecovery = true
            };

            using var env = CreateEnv(nativeMovie, config);
            env.ItemCache.StoreItem(new BaseItemDto
            {
                Id = virtualMovieId,
                Name = nativeMovie.Name,
                Type = BaseItemKind.Movie,
                ProviderIds = new Dictionary<string, string>
                {
                    ["Mediarow"] = "virtual",
                    ["Imdb"] = "tt6677889",
                    ["Tmdb"] = "77777"
                }
            });
            env.ItemCache.StoreItem(new BaseItemDto
            {
                Id = otherVirtualMovieId,
                Name = "Different Movie",
                Type = BaseItemKind.Movie,
                ProviderIds = new Dictionary<string, string>
                {
                    ["Mediarow"] = "virtual",
                    ["Imdb"] = "tt0000001"
                }
            });

            var userManager = AioStreamsPlaybackTests.Proxy<IUserManager>.Create((method, args) => method.Name switch
            {
                "GetUserById" when args?[0] is Guid id && id == user.Id => user,
                _ => null
            });
            var localization = AioStreamsPlaybackTests.Proxy<ILocalizationManager>.Create((_, _) => null);
            var guard = new UserPermissionGuard(userManager, env.Library, localization, env.ItemCache, env.Memory);
            var persistence = new PersistenceService(env.Library, env.ItemCache, NullLogger<PersistenceService>.Instance);
            var resolver = new PlaybackItemResolver(null!, persistence, env.Library, env.ItemCache);
            var filter = new AioStreamsPlaybackFilter(
                env.Library,
                env.Provider,
                NullLogger<AioStreamsPlaybackFilter>.Instance,
                env.ItemCache,
                resolver,
                guard,
                userManager);

            var authPrincipal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, user.Id.ToString("N"))], "TestAuth"));

            // Step 1: Cold GET /Items/{virtualMovieId}/PlaybackInfo resolves virtual -> native and returns unopened sources (LiveStreamId == null).
            var candidates = (await env.Provider.GetMediaSources(nativeMovie, default)).ToArray();
            var getArgs = new Dictionary<string, object?> { ["itemId"] = virtualMovieId, ["userId"] = user.Id };
            var getCtx = BuildContext(new DefaultHttpContext { User = authPrincipal }, "MediaInfo", "GetPlaybackInfo", getArgs);
            await filter.OnActionExecutionAsync(getCtx, () =>
                Task.FromResult(new ActionExecutedContext(getCtx, [], new object())
                {
                    Result = new OkObjectResult(new PlaybackInfoResponse { PlaySessionId = "get-sess", MediaSources = candidates })
                }));
            Assert.Equal(nativeMovie.Id, getArgs["itemId"]);

            // Step 2A: POST /LiveStreams/Open passing virtualMovieId in both query & DTO + prefixed openToken.
            using var openedA = await env.Provider.OpenMediaSource(candidates[0].OpenToken, [], default);
            var prefixedToken = typeof(DynamicAioStreamsMediaSourceProvider).FullName!
                .GetMD5().ToString("N", System.Globalization.CultureInfo.InvariantCulture) + "_" + candidates[0].OpenToken;
            var dtoA = new FakeOpenLiveStreamDto { ItemId = virtualMovieId, OpenToken = prefixedToken, PlaySessionId = "two-step-a" };
            var openArgsA = new Dictionary<string, object?> { ["itemId"] = virtualMovieId, ["openToken"] = prefixedToken, ["openLiveStreamDto"] = dtoA };
            var openCtxA = BuildContext(new DefaultHttpContext { User = authPrincipal }, "MediaInfo", "OpenLiveStream", openArgsA);
            await filter.OnActionExecutionAsync(openCtxA, () =>
            {
                // Verify virtual itemId was rewritten to nativeMovie.Id before OpenLiveStream controller runs.
                Assert.Equal(nativeMovie.Id, openArgsA["itemId"]);
                Assert.Equal(nativeMovie.Id, dtoA.ItemId);
                return Task.FromResult(new ActionExecutedContext(openCtxA, [], new object())
                {
                    Result = new OkObjectResult(new LiveStreamResponse(openedA.MediaSource))
                });
            });

            // Step 3A: /Videos/{virtualMovieId}/stream?static=true remaps to nativeMovie.Id both WITH and WITHOUT liveStreamId.
            var videoWithLiveA = new Dictionary<string, object?>
            {
                ["itemId"] = virtualMovieId,
                ["static"] = true,
                ["liveStreamId"] = openedA.MediaSource.LiveStreamId,
                ["mediaSourceId"] = candidates[0].Id.ToUpperInvariant()
            };
            var videoWithLiveCtxA = BuildContext(new DefaultHttpContext { User = authPrincipal }, "Videos", "GetVideoStream", videoWithLiveA);
            await filter.OnActionExecutionAsync(videoWithLiveCtxA, () => Task.FromResult(new ActionExecutedContext(videoWithLiveCtxA, [], new object())));
            Assert.Equal(nativeMovie.Id, videoWithLiveA["itemId"]);
            Assert.Equal(candidates[0].Id, videoWithLiveA["mediaSourceId"]);

            var videoWithoutLiveA = new Dictionary<string, object?>
            {
                ["itemId"] = virtualMovieId,
                ["static"] = true,
                ["playSessionId"] = "two-step-a",
                ["mediaSourceId"] = candidates[0].Id,
                ["liveStreamId"] = null
            };
            var videoWithoutLiveCtxA = BuildContext(new DefaultHttpContext(), "Videos", "GetVideoStream", videoWithoutLiveA);
            await filter.OnActionExecutionAsync(videoWithoutLiveCtxA, () => Task.FromResult(new ActionExecutedContext(videoWithoutLiveCtxA, [], new object())));
            Assert.Equal(nativeMovie.Id, videoWithoutLiveA["itemId"]);
            Assert.Equal(openedA.MediaSource.LiveStreamId, videoWithoutLiveA["liveStreamId"]);
            await openedA.Close();

            // Step 2B: POST /LiveStreams/Open passing nativeMovie.Id (not virtualMovieId) with openToken still binds recent virtual resolution for this user.
            using var openedB = await env.Provider.OpenMediaSource(candidates[0].OpenToken, [], default);
            var dtoB = new FakeOpenLiveStreamDto { ItemId = nativeMovie.Id, OpenToken = prefixedToken, PlaySessionId = "two-step-b" };
            var openCtxB = BuildContext(new DefaultHttpContext { User = authPrincipal }, "MediaInfo", "OpenLiveStream", new Dictionary<string, object?>
            {
                ["itemId"] = nativeMovie.Id,
                ["openLiveStreamDto"] = dtoB
            });
            await filter.OnActionExecutionAsync(openCtxB, () =>
                Task.FromResult(new ActionExecutedContext(openCtxB, [], new object())
                {
                    Result = new OkObjectResult(new LiveStreamResponse(openedB.MediaSource))
                }));

            var videoWithLiveB = new Dictionary<string, object?>
            {
                ["itemId"] = virtualMovieId,
                ["static"] = true,
                ["liveStreamId"] = openedB.MediaSource.LiveStreamId,
                ["mediaSourceId"] = candidates[0].Id
            };
            var videoWithLiveCtxB = BuildContext(new DefaultHttpContext { User = authPrincipal }, "Videos", "GetVideoStreamByContainer", videoWithLiveB);
            await filter.OnActionExecutionAsync(videoWithLiveCtxB, () => Task.FromResult(new ActionExecutedContext(videoWithLiveCtxB, [], new object())));
            Assert.Equal(nativeMovie.Id, videoWithLiveB["itemId"]);
            await openedB.Close();

            // Step 2C (Spoofing guard): Passing an unrelated cached virtual movie ID must NOT rewrite itemId or bind it as OriginalItemId.
            using var openedC = await env.Provider.OpenMediaSource(candidates[0].OpenToken, [], default);
            var dtoC = new FakeOpenLiveStreamDto { ItemId = otherVirtualMovieId, OpenToken = prefixedToken, PlaySessionId = "two-step-spoof" };
            var openArgsC = new Dictionary<string, object?> { ["itemId"] = otherVirtualMovieId, ["openLiveStreamDto"] = dtoC };
            var openCtxC = BuildContext(new DefaultHttpContext { User = authPrincipal }, "MediaInfo", "OpenLiveStream", openArgsC);
            await filter.OnActionExecutionAsync(openCtxC, () =>
            {
                Assert.Equal(otherVirtualMovieId, openArgsC["itemId"]);
                Assert.Equal(otherVirtualMovieId, dtoC.ItemId);
                return Task.FromResult(new ActionExecutedContext(openCtxC, [], new object())
                {
                    Result = new OkObjectResult(new LiveStreamResponse(openedC.MediaSource))
                });
            });

            var spoofVideoArgs = new Dictionary<string, object?>
            {
                ["itemId"] = otherVirtualMovieId,
                ["static"] = true,
                ["liveStreamId"] = openedC.MediaSource.LiveStreamId,
                ["mediaSourceId"] = candidates[0].Id
            };
            var spoofVideoCtx = BuildContext(new DefaultHttpContext { User = authPrincipal }, "Videos", "GetVideoStream", spoofVideoArgs);
            await filter.OnActionExecutionAsync(spoofVideoCtx, () => Task.FromResult(new ActionExecutedContext(spoofVideoCtx, [], new object())));
            Assert.Equal(otherVirtualMovieId, spoofVideoArgs["itemId"]);
            await openedC.Close();
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private sealed class FakeOpenLiveStreamDto
    {
        public Guid? ItemId { get; set; }
        public string? OpenToken { get; set; }
        public string? PlaySessionId { get; set; }
    }

    private static Task RecordCommand(List<GeneralCommand> commands, GeneralCommand command)
    {
        commands.Add(command);
        return Task.CompletedTask;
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

    private static TestEnv CreateEnv(Movie movie, PluginConfiguration config, Action? onProbe = null)
    {
        var previousPlugin = MediarowPlugin.Instance;
        var root = Path.Combine(Path.GetTempPath(), "mediarow-cc-env-" + Guid.NewGuid().ToString("N"));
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
            "GetItemList" => new List<BaseItem> { movie },
            "GetItemsResult" => new QueryResult<BaseItem>([movie]),
            "GetVirtualFolders" => new List<VirtualFolderInfo>(),
            "UpdateItemAsync" => Task.CompletedTask,
            _ => throw new NotSupportedException(method.Name)
        });
        var encoder = AioStreamsPlaybackTests.Proxy<IMediaEncoder>.Create((_, _) =>
        {
            onProbe?.Invoke();
            return Task.FromResult(new MediaInfo
            {
                Container = "matroska",
                RunTimeTicks = TimeSpan.FromMinutes(100).Ticks,
                MediaStreams =
                [
                    new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "hevc" },
                    new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Language = "eng", IsDefault = true },
                    new MediaStream { Type = MediaStreamType.Audio, Index = 2, Codec = "aac", Language = "jpn" },
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 3, Codec = "subrip", Language = "eng" }
                ]
            });
        });
        var client = new TwoStreamAddon();
        var provider = new ConfigurableProvider(client, library, encoder, memory, itemCache, relay, config);
        return new TestEnv(memory, itemCache, library, provider, previousPlugin, root);
    }

    private sealed class VisibleMovie : Movie
    {
        public override bool IsVisible(User user, bool topParent) => true;
        public override bool IsVisibleStandalone(User user) => true;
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
        public MemoryCache Memory { get; } = memory;
        public DynamicItemCache ItemCache { get; } = itemCache;
        public ILibraryManager Library { get; } = library;
        public DynamicAioStreamsMediaSourceProvider Provider { get; } = provider;

        public void Dispose()
        {
            typeof(MediarowPlugin).GetProperty(nameof(MediarowPlugin.Instance))!.SetValue(null, previousPlugin);
            Memory.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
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

    private sealed class TwoStreamAddon : IAIOStreamsClient
    {
        public bool IsConfigured => true;
        public void InvalidateStreams(string imdbId, int? season = null, int? episode = null) { }

        public Task<AIOStreamsResponse?> GetMovieStreamsAsync(string imdbId, CancellationToken cancellationToken = default) =>
            Task.FromResult<AIOStreamsResponse?>(new AIOStreamsResponse
            {
                Streams =
                [
                    new AIOStream
                    {
                        Name = "[RD+] 4K",
                        Url = "https://cdn.example/release-a.mkv",
                        BehaviorHints = new AIOBehaviorHints { Filename = "release-a.mkv", VideoSize = 10_000_000_000 }
                    },
                    new AIOStream
                    {
                        Name = "[RD+] 1080p",
                        Url = "https://cdn.example/release-b.mkv",
                        BehaviorHints = new AIOBehaviorHints { Filename = "release-b.mkv", VideoSize = 4_000_000_000 }
                    }
                ]
            });

        public Task<AIOStreamsResponse?> GetEpisodeStreamsAsync(string imdbId, int season, int episode, CancellationToken cancellationToken = default) =>
            GetMovieStreamsAsync(imdbId, cancellationToken);
    }

    private sealed class StaticJsonHttpClientFactory(string json) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StaticJsonHandler(json), disposeHandler: false);

        private sealed class StaticJsonHandler(string json) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json)
                });
        }
    }
}
