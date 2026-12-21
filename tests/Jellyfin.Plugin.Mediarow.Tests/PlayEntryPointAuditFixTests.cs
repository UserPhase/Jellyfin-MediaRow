using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

[CollectionDefinition("PlayEntryPointAuditFix", DisableParallelization = true)]
public sealed class PlayEntryPointAuditFixCollection { }

[Collection("PlayEntryPointAuditFix")]
public sealed class PlayEntryPointAuditFixTests
{
    [Fact]
    public async Task DynamicItemEndpointsFilter_GetIntros_ReturnsEmptyQueryResultOfBaseItemDto()
    {
        using var f = new Fixture();
        var movie = f.Movie();
        f.Cache.StoreItem(movie);
        var filter = new DynamicItemEndpointsFilter(f.Cache, NullLogger<DynamicItemEndpointsFilter>.Instance);

        var introsCtx = f.Context("UserLibrary", "GetIntros", new() { ["itemId"] = movie.Id, ["userId"] = f.User.Id });
        await filter.OnActionExecutionAsync(introsCtx, () => throw new Exception("Dynamic GetIntros should be intercepted."));

        var ok = Assert.IsType<OkObjectResult>(introsCtx.Result);
        var queryResult = Assert.IsType<QueryResult<BaseItemDto>>(ok.Value);
        Assert.Empty(queryResult.Items);
        Assert.Equal(0, queryResult.TotalRecordCount);

        var trailersCtx = f.Context("UserLibrary", "GetLocalTrailers", new() { ["itemId"] = movie.Id, ["userId"] = f.User.Id });
        await filter.OnActionExecutionAsync(trailersCtx, () => throw new Exception("Dynamic GetLocalTrailers should be intercepted."));
        var trailersOk = Assert.IsType<OkObjectResult>(trailersCtx.Result);
        Assert.Empty(Assert.IsType<BaseItemDto[]>(trailersOk.Value));
    }

    [Theory]
    [InlineData("N", false)]
    [InlineData("D", false)]
    [InlineData("N", true)]
    public async Task AioStreamsPlaybackFilter_StaticItemIdMediaSource_UsesDefaultCandidateWithoutForceRefresh(string format, bool viaBody)
    {
        using var f = new Fixture();
        var strmPath = Path.Combine(f.Root, "movie.strm");
        await File.WriteAllTextAsync(strmPath, "mediarow://movie/tt1234567");
        var movie = new VisibleMovie { Id = Guid.NewGuid(), Name = "Warm Film", Path = strmPath, ProviderIds = new() { ["Imdb"] = "tt1234567" } };
        var library = Proxy<ILibraryManager>.Create((method, args) =>
            method.Name == "GetItemById" && (Guid)args![0]! == movie.Id ? movie : null);

        using var handler = new CountingTwoStreamHandler();
        var provider = f.CreateAioProvider(library, handler);
        var filter = new AioStreamsPlaybackFilter(library, provider, NullLogger<AioStreamsPlaybackFilter>.Instance);

        // Warm the stream cache first (1 upstream lookup).
        var warmCandidates = (await provider.GetMediaSources(movie, default)).ToArray();
        Assert.Equal(2, warmCandidates.Length);
        Assert.Equal(1, handler.Calls);

        var staticId = movie.Id.ToString(format).ToUpperInvariant();
        var dto = new FakePlaybackInfoDto { MediaSourceId = viaBody ? staticId : null, AutoOpenLiveStream = false };
        var args = new Dictionary<string, object?> { ["itemId"] = movie.Id, ["playbackInfoDto"] = dto };
        if (!viaBody)
        {
            args["mediaSourceId"] = staticId;
        }

        var ctx = f.Context("MediaInfo", "GetPostedPlaybackInfo", args);
        await filter.OnActionExecutionAsync(ctx, () =>
            Task.FromResult(new ActionExecutedContext(ctx, [], new object())
            {
                Result = new OkObjectResult(new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = warmCandidates[0].Id }] })
            }));

        Assert.Equal(1, handler.Calls);
        Assert.Equal(warmCandidates[0].Id, args["mediaSourceId"]);
        Assert.Equal(warmCandidates[0].Id, dto.MediaSourceId);
        Assert.Equal(true, args["autoOpenLiveStream"]);
        Assert.True(dto.AutoOpenLiveStream);
    }

    [Fact]
    public async Task AioStreamsPlaybackFilter_EmptyQueryDoesNotShadowBodyMediaSourceOrLiveStream()
    {
        using var f = new Fixture();
        var strmPath = Path.Combine(f.Root, "movie.strm");
        await File.WriteAllTextAsync(strmPath, "mediarow://movie/tt1234567");
        var movie = new VisibleMovie { Id = Guid.NewGuid(), Name = "Film", Path = strmPath, ProviderIds = new() { ["Imdb"] = "tt1234567" } };
        var library = Proxy<ILibraryManager>.Create((method, args) =>
            method.Name == "GetItemById" && (Guid)args![0]! == movie.Id ? movie : null);

        using var handler = new CountingTwoStreamHandler();
        var provider = f.CreateAioProvider(library, handler);
        var filter = new AioStreamsPlaybackFilter(library, provider, NullLogger<AioStreamsPlaybackFilter>.Instance);

        var candidates = (await provider.GetMediaSources(movie, default)).ToArray();
        Assert.Equal(2, candidates.Length);
        Assert.Equal(1, handler.Calls);

        // 1. Empty query ?mediaSourceId= must not shadow body.MediaSourceId (second candidate).
        var mediaDto = new FakePlaybackInfoDto { MediaSourceId = candidates[1].Id, AutoOpenLiveStream = false };
        var mediaArgs = new Dictionary<string, object?>
        {
            ["itemId"] = movie.Id,
            ["mediaSourceId"] = "",
            ["playbackInfoDto"] = mediaDto
        };
        var mediaCtx = f.Context("MediaInfo", "GetPostedPlaybackInfo", mediaArgs);
        await filter.OnActionExecutionAsync(mediaCtx, () =>
            Task.FromResult(new ActionExecutedContext(mediaCtx, [], new object())
            {
                Result = new OkObjectResult(new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = candidates[1].Id }] })
            }));

        Assert.Equal(1, handler.Calls);
        Assert.Equal(candidates[1].Id, mediaDto.MediaSourceId);
        Assert.Equal(candidates[1].Id, mediaArgs["mediaSourceId"]);
        Assert.True(mediaDto.AutoOpenLiveStream);

        // 2. Empty query ?liveStreamId= must not shadow body.LiveStreamId.
        var liveDto = new FakePlaybackInfoDto { MediaSourceId = candidates[1].Id, LiveStreamId = "live-active-1", AutoOpenLiveStream = false };
        var liveArgs = new Dictionary<string, object?>
        {
            ["itemId"] = movie.Id,
            ["mediaSourceId"] = "",
            ["liveStreamId"] = "   ",
            ["playbackInfoDto"] = liveDto
        };
        var liveCtx = f.Context("MediaInfo", "GetPostedPlaybackInfo", liveArgs);
        await filter.OnActionExecutionAsync(liveCtx, () =>
            Task.FromResult(new ActionExecutedContext(liveCtx, [], new object())
            {
                Result = new OkObjectResult(new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = candidates[1].Id, LiveStreamId = "live-active-1" }] })
            }));

        Assert.Equal(1, handler.Calls);
        Assert.Equal("live-active-1", liveArgs["liveStreamId"]);
        Assert.Equal(candidates[1].Id, liveDto.MediaSourceId);
        Assert.False(liveDto.AutoOpenLiveStream);
        Assert.False(liveArgs.ContainsKey("autoOpenLiveStream"));
    }

    [Fact]
    public async Task LanguagePreferenceFilter_GetPlaybackInfo_AppliesPreferencesCachesDecisionAndUpdatesSeriesMemory()
    {
        using var f = new Fixture();
        var seriesId = Guid.NewGuid();
        var episode = new VisibleEpisode
        {
            Id = Guid.NewGuid(),
            Name = "Episode 1",
            SeriesId = seriesId,
            SeriesName = "Anime Show",
            OriginalLanguage = "en"
        };
        var streams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Audio, Index = 1, Language = "eng", IsDefault = true },
            new() { Type = MediaStreamType.Audio, Index = 2, Language = "jpn" },
            new() { Type = MediaStreamType.Subtitle, Index = 3, Language = "eng" }
        };
        var source = new MediaSourceInfo
        {
            Id = episode.Id.ToString("N"),
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = streams
        };

        var library = Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemById" when (Guid)args![0]! == episode.Id => episode,
            "GetVirtualFolders" => new List<VirtualFolderInfo>(),
            _ => null
        });
        var media = Proxy<IMediaSourceManager>.Create((method, _) =>
            method.Name == "GetStaticMediaSources" ? new List<MediaSourceInfo> { source } : throw new NotSupportedException(method.Name));

        var config = new PluginConfiguration
        {
            Enabled = true,
            UserLanguagePreferences =
            [
                new UserLanguagePreference
                {
                    UserId = f.User.Id.ToString("N"),
                    PreferOriginalAudio = false,
                    AudioLanguages = ["jpn"],
                    SubtitleLanguages = ["eng"],
                    SubtitleMode = SubtitleMode.Always,
                    RememberSeriesChoices = true
                }
            ]
        };

        int saves = 0;
        var filter = new LanguagePreferenceFilter(library, f.Users, media, null!, f.Memory, NullLogger<LanguagePreferenceFilter>.Instance, f.Guard(library))
        {
            Config = config,
            SaveConfiguration = () => saves++
        };

        // 1. Native GET /Items/{id}/PlaybackInfo (no playbackInfoDto body) applies preferences and caches TrackDecision.
        var autoArgs = new Dictionary<string, object?> { ["itemId"] = episode.Id, ["userId"] = f.User.Id };
        var autoCtx = f.Context("MediaInfo", "GetPlaybackInfo", autoArgs);
        await filter.OnActionExecutionAsync(autoCtx, () =>
            Task.FromResult(new ActionExecutedContext(autoCtx, [], new object()) { Result = new OkObjectResult(new PlaybackInfoResponse()) }));

        Assert.Equal(2, autoArgs["audioStreamIndex"]);
        Assert.Equal(3, autoArgs["subtitleStreamIndex"]);
        Assert.Equal(source.Id, autoArgs["mediaSourceId"]);
        var cachedAuto = f.Memory.Get<TrackDecision>(TrackDecision.CacheKey(f.User.Id, episode.Id, config.PlaybackLanguageScope));
        Assert.NotNull(cachedAuto);
        Assert.Equal(2, cachedAuto.AudioStreamIndex);
        Assert.Equal(3, cachedAuto.SubtitleStreamIndex);
        Assert.False(cachedAuto.AudioManual);
        Assert.Equal(0, saves);

        // 2. Native GET with explicit non-default audioStreamIndex records manual TrackDecision and updates SeriesLanguageMemory.
        var manualArgs = new Dictionary<string, object?> { ["itemId"] = episode.Id, ["userId"] = f.User.Id, ["audioStreamIndex"] = 2 };
        var manualCtx = f.Context("MediaInfo", "GetPlaybackInfo", manualArgs);
        await filter.OnActionExecutionAsync(manualCtx, () =>
            Task.FromResult(new ActionExecutedContext(manualCtx, [], new object()) { Result = new OkObjectResult(new PlaybackInfoResponse()) }));

        var cachedManual = f.Memory.Get<TrackDecision>(TrackDecision.CacheKey(f.User.Id, episode.Id, config.PlaybackLanguageScope));
        Assert.NotNull(cachedManual);
        Assert.True(cachedManual.AudioManual);
        Assert.Equal(1, saves);
        Assert.Single(config.UserLanguagePreferences[0].SeriesOverrides);

        // 3. Empty query ?mediaSourceId= on POST must not shadow body.MediaSourceId.
        var postDto = new FakePlaybackInfoDto { MediaSourceId = source.Id, AudioStreamIndex = 1, SubtitleStreamIndex = -1 };
        var postArgs = new Dictionary<string, object?>
        {
            ["itemId"] = episode.Id,
            ["userId"] = f.User.Id,
            ["mediaSourceId"] = "",
            ["playbackInfoDto"] = postDto
        };
        var postCtx = f.Context("MediaInfo", "GetPostedPlaybackInfo", postArgs);
        await filter.OnActionExecutionAsync(postCtx, () =>
            Task.FromResult(new ActionExecutedContext(postCtx, [], new object()) { Result = new OkObjectResult(new PlaybackInfoResponse()) }));

        Assert.Equal(2, postArgs["audioStreamIndex"]);
        Assert.Equal(3, postArgs["subtitleStreamIndex"]);
        Assert.Equal(2, postDto.AudioStreamIndex);
        Assert.Equal(3, postDto.SubtitleStreamIndex);
    }

    [Fact]
    public async Task ItemLookupFilter_GetItem_RecoversExpiredVirtualMovieFromResumeTrackerWithoutPollutingCache()
    {
        using var f = new Fixture();
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var virtualMovie = f.Movie();
        tracker.SaveResumeItem(f.User.Id, virtualMovie, 123_456);
        Assert.Null(f.Cache.GetItem(virtualMovie.Id));

        var strmPath = Path.Combine(f.Root, "resume-movie.strm");
        await File.WriteAllTextAsync(strmPath, "mediarow://movie/tt1234567");
        var nativeMovie = new VisibleMovie { Id = Guid.NewGuid(), Name = "Resumed Film", Path = strmPath, ProviderIds = virtualMovie.ProviderIds! };
        var library = Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemById" when (Guid)args![0]! == nativeMovie.Id => nativeMovie,
            "GetItemsResult" => new QueryResult<BaseItem>([nativeMovie]),
            _ => null
        });

        var persistence = new TestPersistence(library, f.Cache, f.Config);
        var resolver = new PlaybackItemResolver(null!, persistence, library, f.Cache);
        using var handler = new CountingTwoStreamHandler();
        var provider = f.CreateAioProvider(library, handler);
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");
        var filter = new ItemLookupFilter(
            f.Cache, null!, null!, persistence, host, library, null!, f.Users, tracker,
            NullLogger<ItemLookupFilter>.Instance, provider, resolver, f.Guard(library), null!);

        // Owner user resolves expired Continue Watching virtual movie to its native library item.
        var ctx = f.Context("UserLibrary", "GetItem", new() { ["itemId"] = virtualMovie.Id, ["userId"] = f.User.Id });
        bool nextCalled = false;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(ctx, [], new object()) { Result = new OkObjectResult(new BaseItemDto { Id = nativeMovie.Id }) });
        });

        Assert.True(nextCalled);
        Assert.Equal(nativeMovie.Id, ctx.ActionArguments["itemId"]);
        Assert.Null(f.Cache.GetItem(virtualMovie.Id));

        // Another user cannot resolve User A's private resume snapshot.
        var otherUser = new User("other", "test", "test") { Id = Guid.NewGuid(), MaxParentalRatingScore = 13 };
        otherUser.SetPermission(PermissionKind.EnableAllFolders, true);
        var usersBoth = Proxy<IUserManager>.Create((_, args) => (Guid)args![0]! == otherUser.Id ? otherUser : f.User);
        var otherGuard = new UserPermissionGuard(usersBoth, library,
            Proxy<ILocalizationManager>.Create((_, args) => new ParentalRatingScore((string)args![0]! == "PG" ? 10 : 17, null)), f.Cache, f.Memory);
        var otherFilter = new ItemLookupFilter(
            f.Cache, null!, null!, persistence, host, library, null!, usersBoth, tracker,
            NullLogger<ItemLookupFilter>.Instance, provider, resolver, otherGuard, null!);
        var otherCtx = f.ContextForUser(otherUser.Id, "UserLibrary", "GetItem", new() { ["itemId"] = virtualMovie.Id, ["userId"] = otherUser.Id });
        bool otherNextCalled = false;
        await otherFilter.OnActionExecutionAsync(otherCtx, () =>
        {
            otherNextCalled = true;
            return Task.FromResult(new ActionExecutedContext(otherCtx, [], new object()) { Result = new NotFoundResult() });
        });

        Assert.True(otherNextCalled);
        Assert.Equal(virtualMovie.Id, otherCtx.ActionArguments["itemId"]);
        Assert.Null(f.Cache.GetItem(virtualMovie.Id));
    }

    [Fact]
    public async Task ItemLookupFilter_GetItem_EnforcesCanViewAndBrowseOnlyIsolationOnResumeSnapshot()
    {
        using var f = new Fixture();
        f.Config.EnablePersistence = false;
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);

        var allowedMovie = f.Movie();
        tracker.SaveResumeItem(f.User.Id, allowedMovie, 55_000);
        var restrictedMovie = f.Movie();
        restrictedMovie.OfficialRating = "R";
        tracker.SaveResumeItem(f.User.Id, restrictedMovie, 99_000);

        var library = Proxy<ILibraryManager>.Create((_, _) => null);
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");
        var filter = new ItemLookupFilter(
            f.Cache, null!, null!, null!, host, library, null!, f.Users, tracker,
            NullLogger<ItemLookupFilter>.Instance, null!, null!, f.Guard(library), null!);

        // Allowed snapshot returns detached DTO with user resume ticks and empty MediaSources, never populating shared cache.
        var okCtx = f.Context("UserLibrary", "GetItem", new() { ["itemId"] = allowedMovie.Id, ["userId"] = f.User.Id });
        await filter.OnActionExecutionAsync(okCtx, () => throw new Exception("Browse-only snapshot should be served directly."));
        var okDto = Assert.IsType<BaseItemDto>(Assert.IsType<OkObjectResult>(okCtx.Result).Value);
        Assert.Equal(allowedMovie.Id, okDto.Id);
        Assert.Equal(55_000, okDto.UserData?.PlaybackPositionTicks);
        Assert.Empty(okDto.MediaSources!);
        Assert.Null(f.Cache.GetItem(allowedMovie.Id));

        // Restricted snapshot is blocked with 404 by UserPermissionGuard.CanView.
        var deniedCtx = f.Context("UserLibrary", "GetItem", new() { ["itemId"] = restrictedMovie.Id, ["userId"] = f.User.Id });
        await filter.OnActionExecutionAsync(deniedCtx, () => throw new Exception("Restricted snapshot must not fall through."));
        Assert.IsType<NotFoundResult>(deniedCtx.Result);
        Assert.Null(f.Cache.GetItem(restrictedMovie.Id));
    }

    [Theory]
    [InlineData("UserLibrary", "GetItem")]
    [InlineData("Items", "GetItems")]
    public async Task ItemLookupFilter_ResolvesExpiredVirtualEpisodeFromResumeTracker(string controller, string action)
    {
        using var f = new Fixture();
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var virtualSeriesId = Guid.NewGuid();
        var virtualEpisode = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Episode,
            Name = "Second Episode",
            SeriesId = virtualSeriesId,
            SeriesName = "Resumed Show",
            ParentIndexNumber = 1,
            IndexNumber = 2,
            OfficialRating = "PG",
            ProviderIds = new Dictionary<string, string>
            {
                ["Mediarow"] = "episode:tt7654321:1:2",
                ["SeriesImdb"] = "tt7654321"
            }
        };
        tracker.SaveResumeItem(f.User.Id, virtualEpisode, 77_000);
        Assert.Null(f.Cache.GetItem(virtualEpisode.Id));

        var epPath = Path.Combine(f.Root, "Show S01E02.strm");
        await File.WriteAllTextAsync(epPath, "mediarow://tv/tt7654321/1/2");
        var nativeSeries = new VisibleSeries
        {
            Id = Guid.NewGuid(),
            Name = "Resumed Show",
            Path = Path.Combine(f.Root, "Resumed Show"),
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt7654321" }
        };
        var nativeEpisode = new VisibleEpisode
        {
            Id = Guid.NewGuid(),
            Name = "Second Episode",
            SeriesId = nativeSeries.Id,
            ParentIndexNumber = 1,
            IndexNumber = 2,
            OriginalLanguage = "en",
            Path = epPath
        };

        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemById")
            {
                var id = (Guid)args![0]!;
                if (id == nativeSeries.Id) return nativeSeries;
                if (id == nativeEpisode.Id) return nativeEpisode;
                return null;
            }

            if (method.Name == "GetItemsResult")
            {
                var query = Assert.IsType<InternalItemsQuery>(args![0]);
                return query.IncludeItemTypes.Contains(BaseItemKind.Episode)
                    ? new QueryResult<BaseItem>([nativeEpisode])
                    : new QueryResult<BaseItem>([nativeSeries]);
            }

            return null;
        });

        var persistence = new TestPersistence(library, f.Cache, f.Config);
        var resolver = new PlaybackItemResolver(null!, persistence, library, f.Cache);
        using var handler = new CountingTwoStreamHandler();
        var provider = f.CreateAioProvider(library, handler);
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");
        var filter = new ItemLookupFilter(
            f.Cache, null!, null!, persistence, host, library, null!, f.Users, tracker,
            NullLogger<ItemLookupFilter>.Instance, provider, resolver, f.Guard(library), null!);

        var args = action == "GetItem"
            ? new Dictionary<string, object?> { ["itemId"] = virtualEpisode.Id, ["userId"] = f.User.Id }
            : new Dictionary<string, object?> { ["ids"] = new[] { virtualEpisode.Id }, ["userId"] = f.User.Id };
        var ctx = f.Context(controller, action, args);

        bool nextCalled = false;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            nextCalled = true;
            object payload = action == "GetItem"
                ? new BaseItemDto { Id = nativeEpisode.Id, Type = BaseItemKind.Episode }
                : new QueryResult<BaseItemDto>([new BaseItemDto { Id = nativeEpisode.Id, Type = BaseItemKind.Episode }]);
            return Task.FromResult(new ActionExecutedContext(ctx, [], new object()) { Result = new OkObjectResult(payload) });
        });

        Assert.True(nextCalled);
        if (action == "GetItem")
        {
            Assert.Equal(nativeEpisode.Id, ctx.ActionArguments["itemId"]);
        }
        else
        {
            Assert.Equal([nativeEpisode.Id], Assert.IsType<Guid[]>(ctx.ActionArguments["ids"]));
        }

        Assert.Null(f.Cache.GetItem(virtualEpisode.Id));
    }

    [Theory]
    [InlineData("UserLibrary", "GetItem")]
    [InlineData("Items", "GetItems")]
    public async Task ItemLookupFilter_DeniesRestrictedVirtualEpisodeFromResumeTracker(string controller, string action)
    {
        using var f = new Fixture();
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var restrictedEpisode = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Episode,
            Name = "Restricted Episode",
            SeriesId = Guid.NewGuid(),
            SeriesName = "Restricted Show",
            ParentIndexNumber = 1,
            IndexNumber = 1,
            OfficialRating = "R",
            ProviderIds = new Dictionary<string, string>
            {
                ["Mediarow"] = "episode:tt9999999:1:1",
                ["SeriesImdb"] = "tt9999999"
            }
        };
        tracker.SaveResumeItem(f.User.Id, restrictedEpisode, 42_000);

        var library = Proxy<ILibraryManager>.Create((_, _) => null);
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");
        var filter = new ItemLookupFilter(
            f.Cache, null!, null!, null!, host, library, null!, f.Users, tracker,
            NullLogger<ItemLookupFilter>.Instance, null!, null!, f.Guard(library), null!);

        var args = action == "GetItem"
            ? new Dictionary<string, object?> { ["itemId"] = restrictedEpisode.Id, ["userId"] = f.User.Id }
            : new Dictionary<string, object?> { ["ids"] = new[] { restrictedEpisode.Id }, ["userId"] = f.User.Id };
        var ctx = f.Context(controller, action, args);

        await filter.OnActionExecutionAsync(ctx, () => throw new Exception("Restricted virtual episode should not resolve or fall through."));

        if (action == "GetItem")
        {
            Assert.IsType<NotFoundResult>(ctx.Result);
        }
        else
        {
            var result = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(ctx.Result).Value);
            Assert.Empty(result.Items);
            Assert.Equal(0, result.TotalRecordCount);
        }

        Assert.Null(f.Cache.GetItem(restrictedEpisode.Id));
    }

    [Fact]
    public async Task AioStreamsPlaybackFilter_VirtualMovieWithOriginalVirtualIdAsMediaSource_DoesNotForceRefresh()
    {
        using var f = new Fixture();
        var virtualMovie = f.Movie();
        f.Cache.StoreItem(virtualMovie);

        var strmPath = Path.Combine(f.Root, "virtual-play.strm");
        await File.WriteAllTextAsync(strmPath, "mediarow://movie/tt1234567");
        var nativeMovie = new VisibleMovie { Id = Guid.NewGuid(), Name = "Film", Path = strmPath, ProviderIds = virtualMovie.ProviderIds! };
        var library = Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetItemById" when (Guid)args![0]! == nativeMovie.Id => nativeMovie,
            "GetItemsResult" => new QueryResult<BaseItem>([nativeMovie]),
            _ => null
        });

        var persistence = new TestPersistence(library, f.Cache, f.Config);
        var resolver = new PlaybackItemResolver(null!, persistence, library, f.Cache);
        using var handler = new CountingTwoStreamHandler();
        var provider = f.CreateAioProvider(library, handler);
        var filter = new AioStreamsPlaybackFilter(
            library, provider, NullLogger<AioStreamsPlaybackFilter>.Instance,
            f.Cache, resolver, f.Guard(library), f.Users);

        var warm = (await provider.GetMediaSources(nativeMovie, default)).ToArray();
        Assert.Equal(1, handler.Calls);

        var dto = new FakePlaybackInfoDto { MediaSourceId = virtualMovie.Id.ToString("N") };
        var args = new Dictionary<string, object?>
        {
            ["itemId"] = virtualMovie.Id,
            ["userId"] = f.User.Id,
            ["mediaSourceId"] = "",
            ["playbackInfoDto"] = dto
        };
        var ctx = f.Context("MediaInfo", "GetPostedPlaybackInfo", args);
        await filter.OnActionExecutionAsync(ctx, () =>
            Task.FromResult(new ActionExecutedContext(ctx, [], new object())
            {
                Result = new OkObjectResult(new PlaybackInfoResponse { MediaSources = [new MediaSourceInfo { Id = warm[0].Id }] })
            }));

        Assert.Equal(1, handler.Calls);
        Assert.Equal(nativeMovie.Id, args["itemId"]);
        Assert.Equal(warm[0].Id, args["mediaSourceId"]);
        Assert.Equal(warm[0].Id, dto.MediaSourceId);
    }

    private sealed class FakePlaybackInfoDto
    {
        public string? MediaSourceId { get; set; }
        public string? LiveStreamId { get; set; }
        public bool? AutoOpenLiveStream { get; set; }
        public int? AudioStreamIndex { get; set; }
        public int? SubtitleStreamIndex { get; set; }
    }

    private sealed class CountingTwoStreamHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"streams":[{"name":"[RD] 2160p","url":"https://media.test/4k.mkv","behaviorHints":{"filename":"movie.2160p.mkv","videoSize":4000}},{"name":"[RD] 1080p","url":"https://media.test/1080p.mkv","behaviorHints":{"filename":"movie.1080p.mkv","videoSize":2000}}]}""",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

    private sealed class TestPersistence(ILibraryManager library, DynamicItemCache cache, PluginConfiguration config)
        : PersistenceService(library, cache, NullLogger<PersistenceService>.Instance)
    {
        protected override PluginConfiguration Config => config;
    }

    private sealed class VisibleSeries : Series
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class VisibleMovie : Movie
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class VisibleEpisode : Episode
    {
        public override LocationType LocationType => LocationType.FileSystem;
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class TestPlugin(IApplicationPaths paths, IXmlSerializer serializer, PluginConfiguration config)
        : MediarowPlugin(paths, serializer, NullLogger<MediarowPlugin>.Instance)
    {
        public void SetConfig() => Configuration = config;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly MediarowPlugin? _original = MediarowPlugin.Instance;
        public readonly string Root = Path.Combine(Path.GetTempPath(), "mediarow-audit-fix-" + Guid.NewGuid().ToString("N"));
        public readonly MemoryCache Memory = new(new MemoryCacheOptions());
        public readonly User User = new("caller", "test", "test") { Id = Guid.NewGuid(), MaxParentalRatingScore = 13 };
        public readonly PluginConfiguration Config = new()
        {
            Enabled = true,
            EnablePersistence = true,
            TriggerLibraryScan = true,
            StreamProvider = StreamProvider.AIOStreams,
            AIOStreamsUrl = "https://addon.test",
            EnableStreamRecovery = false,
            HomeRowContentCategories = ["Movies", "Series"]
        };
        public readonly IApplicationPaths Paths;
        public readonly IUserManager Users;
        public readonly DynamicItemCache Cache;

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Config.PersistentLibraryPath = Root;
            Paths = Proxy<IApplicationPaths>.Create((_, _) => Root);
            new TestPlugin(Paths, Proxy<IXmlSerializer>.Create((_, _) => null), Config).SetConfig();
            User.SetPermission(PermissionKind.EnableAllFolders, true);
            Users = Proxy<IUserManager>.Create((_, _) => User);
            Cache = new(Memory, NullLogger<DynamicItemCache>.Instance);
        }

        public BaseItemDto Movie() => new()
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Movie,
            Name = "Audit Fix Movie",
            OfficialRating = "PG",
            RunTimeTicks = 200_000,
            ProviderIds = new Dictionary<string, string> { ["Mediarow"] = "movie:tt1234567", ["Imdb"] = "tt1234567" }
        };

        public DynamicAioStreamsMediaSourceProvider CreateAioProvider(ILibraryManager library, HttpMessageHandler handler)
        {
            var host = Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");
            var httpFactory = Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(handler, disposeHandler: false));
            var client = new AIOStreamsClient(httpFactory, Memory, NullLogger<AIOStreamsClient>.Instance);
            var resolver = new StreamResolverService(client, null, NullLogger<StreamResolverService>.Instance);
            return new DynamicAioStreamsMediaSourceProvider(
                client, library, null!, Memory, NullLogger<DynamicAioStreamsMediaSourceProvider>.Instance,
                Cache, new AioStreamsHttpRelay(Memory, host), null, resolver);
        }

        public UserPermissionGuard Guard(ILibraryManager library) => new(
            Users,
            library,
            Proxy<ILocalizationManager>.Create((_, args) => new ParentalRatingScore((string)args![0]! == "PG" ? 10 : 17, null)),
            Cache,
            Memory);

        public ActionExecutingContext Context(string controller, string action, Dictionary<string, object?> args)
            => ContextForUser(User.Id, controller, action, args);

        public ActionExecutingContext ContextForUser(Guid userId, string controller, string action, Dictionary<string, object?> args) => new(
            new ActionContext(
                new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, userId.ToString())], "test"))
                },
                new RouteData(),
                new ControllerActionDescriptor { ControllerName = controller, ActionName = action }),
            [],
            args,
            new object());

        public void Dispose()
        {
            typeof(MediarowPlugin).GetProperty(nameof(MediarowPlugin.Instance))!.SetValue(null, _original);
            Memory.Dispose();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    public class Proxy<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[]?, object?> _invoke = null!;
        public static T Create(Func<MethodInfo, object?[]?, object?> invoke)
        {
            var value = Create<T, Proxy<T>>();
            ((Proxy<T>)(object)value)._invoke = invoke;
            return value;
        }
        protected override object? Invoke(MethodInfo? method, object?[]? args) => _invoke(method!, args);
    }
}
