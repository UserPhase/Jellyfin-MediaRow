using System.Reflection;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.HomeScreen;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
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

[Collection("PluginInstance")]
public sealed class ContinueWatchingRemovalTests
{
    [Fact]
    public async Task RemoveVirtualOnlyItemClearsTrackerPersistsAcrossReloadAndDisablesHttpCache()
    {
        using var f = new Fixture();
        var movie = f.VirtualMovie("tt0113277");
        f.Cache.StoreItem(movie);
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        tracker.SaveResumeItem(f.UserA.Id, movie, 12_000_000);

        var manager = f.CreateManager(tracker);
        var controller = f.CreateHomeController(f.UserA, tracker, manager);

        var before = await controller.GetSection("Mediarow_ContinueWatching", f.UserA.Id);
        Assert.Single(before.Value!.Items);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());

        Assert.IsType<NoContentResult>(controller.RemoveFromContinueWatching(movie.Id, f.UserA.Id));

        Assert.Equal(0, tracker.GetResumeTicks(f.UserA.Id, movie.Id));
        Assert.Empty(tracker.GetTrackedItemSnapshots(f.UserA.Id));
        Assert.Empty((await manager.ExecuteAsync("Mediarow_ContinueWatching", new HomeSectionRequest { UserId = f.UserA.Id })).Items);

        // Reload from disk to verify durable removal.
        var reloaded = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        Assert.Equal(0, reloaded.GetResumeTicks(f.UserA.Id, movie.Id));
        Assert.Empty(reloaded.GetTrackedItemSnapshots(f.UserA.Id));
    }

    [Fact]
    public void RemoveImportedNativeItemClearsBothVirtualTrackerAndNativeUserDataPreservingPlayedState()
    {
        using var f = new Fixture();
        var virtualMovie = f.VirtualMovie("tt0468569");
        f.Cache.StoreItem(virtualMovie);
        var nativeMovie = new VisibleMovie
        {
            Id = Guid.NewGuid(),
            Name = "The Dark Knight",
            RunTimeTicks = 90_000_000,
            ProviderIds = new() { ["Imdb"] = "tt0468569" }
        };
        f.LibraryItems[nativeMovie.Id] = nativeMovie;

        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        tracker.SaveResumeItem(f.UserA.Id, virtualMovie, 25_000_000);

        var lastPlayed = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        f.SetNativeUserData(f.UserA.Id, nativeMovie.Id, new UserItemData
        {
            Key = nativeMovie.Id.ToString("N"),
            PlaybackPositionTicks = 25_000_000,
            Played = true,
            PlayCount = 2,
            IsFavorite = true,
            LastPlayedDate = lastPlayed
        });

        var controller = f.CreateHomeController(f.UserA, tracker, f.CreateManager(tracker));
        Assert.IsType<NoContentResult>(controller.RemoveFromContinueWatching(virtualMovie.Id, f.UserA.Id));

        Assert.Empty(tracker.GetTrackedItemSnapshots(f.UserA.Id));
        var updated = f.GetNativeUserData(f.UserA.Id, nativeMovie.Id);
        Assert.Equal(0, updated.PlaybackPositionTicks);
        Assert.True(updated.Played);
        Assert.Equal(2, updated.PlayCount);
        Assert.True(updated.IsFavorite);
        Assert.Equal(lastPlayed, updated.LastPlayedDate);
        Assert.Equal(1, f.SaveUserDataCalls);
        Assert.Equal(UserDataSaveReason.UpdateUserData, f.LastSaveReason);
    }

    [Fact]
    public void RemoveByNativeIdAlsoClearsFormerVirtualIdentityAndPreservesMultiUserIsolation()
    {
        using var f = new Fixture();
        var virtualMovie = f.VirtualMovie("tt1375666");
        f.Cache.StoreItem(virtualMovie);
        var nativeMovie = new VisibleMovie
        {
            Id = Guid.NewGuid(),
            Name = "Inception",
            RunTimeTicks = 88_000_000,
            ProviderIds = new() { ["Imdb"] = "tt1375666" }
        };
        f.LibraryItems[nativeMovie.Id] = nativeMovie;

        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        tracker.SaveResumeItem(f.UserA.Id, virtualMovie, 15_000_000);
        tracker.SaveResumeItem(f.UserB.Id, virtualMovie, 33_000_000);

        f.SetNativeUserData(f.UserA.Id, nativeMovie.Id, new UserItemData { Key = "a", PlaybackPositionTicks = 15_000_000 });
        f.SetNativeUserData(f.UserB.Id, nativeMovie.Id, new UserItemData { Key = "b", PlaybackPositionTicks = 33_000_000 });

        var controller = f.CreateHomeController(f.UserA, tracker, f.CreateManager(tracker));
        Assert.IsType<NoContentResult>(controller.RemoveFromContinueWatching(nativeMovie.Id, f.UserA.Id));

        // User A is cleared in both virtual tracker and native UserData.
        Assert.Empty(tracker.GetTrackedItemSnapshots(f.UserA.Id));
        Assert.Equal(0, f.GetNativeUserData(f.UserA.Id, nativeMovie.Id).PlaybackPositionTicks);

        // User B is completely untouched.
        Assert.Equal(33_000_000, tracker.GetResumeTicks(f.UserB.Id, virtualMovie.Id));
        Assert.Single(tracker.GetTrackedItemSnapshots(f.UserB.Id));
        Assert.Equal(33_000_000, f.GetNativeUserData(f.UserB.Id, nativeMovie.Id).PlaybackPositionTicks);
    }

    [Fact]
    public async Task TrailingPlaybackStoppedDoesNotResurrectDismissedItemUntilNewPlaybackStarts()
    {
        using var f = new Fixture();
        var virtualMovie = f.VirtualMovie("tt0133093");
        f.Cache.StoreItem(virtualMovie);
        var nativeMovie = new VisibleMovie
        {
            Id = Guid.NewGuid(),
            Name = "The Matrix",
            RunTimeTicks = 80_000_000,
            ProviderIds = new() { ["Imdb"] = "tt0133093" }
        };
        f.LibraryItems[nativeMovie.Id] = nativeMovie;

        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        tracker.SaveResumeItem(f.UserA.Id, virtualMovie, 18_000_000);
        f.SetNativeUserData(f.UserA.Id, nativeMovie.Id, new UserItemData { Key = "m", PlaybackPositionTicks = 18_000_000 });

        var controller = f.CreateHomeController(f.UserA, tracker, f.CreateManager(tracker));
        Assert.IsType<NoContentResult>(controller.RemoveFromContinueWatching(virtualMovie.Id, f.UserA.Id));

        var filter = new VirtualPlaybackProgressFilter(
            f.Cache, tracker, NullLogger<VirtualPlaybackProgressFilter>.Instance,
            f.Guard(), f.Library, f.Users, f.UserData);

        // Trailing ReportPlaybackStopped for the virtual item must be suppressed.
        var trailingVirtualStop = f.ActionContext(f.UserA, "Playstate", "ReportPlaybackStopped", new()
        {
            ["info"] = new PlaybackStopInfo { ItemId = virtualMovie.Id, PositionTicks = 18_500_000 }
        });
        await filter.OnActionExecutionAsync(trailingVirtualStop, () => Task.FromResult(
            new ActionExecutedContext(trailingVirtualStop, [], new object()) { Result = new NoContentResult() }));
        Assert.Equal(0, tracker.GetResumeTicks(f.UserA.Id, virtualMovie.Id));
        Assert.Empty(tracker.GetTrackedItemSnapshots(f.UserA.Id));

        // Trailing ReportPlaybackStopped for the native copy (simulating Jellyfin writing position back during next()) must also be reset.
        var trailingNativeStop = f.ActionContext(f.UserA, "Playstate", "ReportPlaybackStopped", new()
        {
            ["info"] = new PlaybackStopInfo { ItemId = nativeMovie.Id, PositionTicks = 18_500_000 }
        });
        await filter.OnActionExecutionAsync(trailingNativeStop, () =>
        {
            f.GetNativeUserData(f.UserA.Id, nativeMovie.Id).PlaybackPositionTicks = 18_500_000;
            return Task.FromResult(new ActionExecutedContext(trailingNativeStop, [], new object()) { Result = new NoContentResult() });
        });
        Assert.Equal(0, f.GetNativeUserData(f.UserA.Id, nativeMovie.Id).PlaybackPositionTicks);
        Assert.Empty(new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance).GetTrackedItemSnapshots(f.UserA.Id));

        // A new explicit ReportPlaybackStart clears the dismissal so future progress saves normally.
        var newStart = f.ActionContext(f.UserA, "Playstate", "ReportPlaybackStart", new()
        {
            ["info"] = new PlaybackStartInfo { ItemId = virtualMovie.Id, PositionTicks = 0 }
        });
        await filter.OnActionExecutionAsync(newStart, () => Task.FromResult(
            new ActionExecutedContext(newStart, [], new object()) { Result = new NoContentResult() }));

        var newProgress = f.ActionContext(f.UserA, "Playstate", "ReportPlaybackStopped", new()
        {
            ["info"] = new PlaybackStopInfo { ItemId = virtualMovie.Id, PositionTicks = 22_000_000 }
        });
        await filter.OnActionExecutionAsync(newProgress, () => Task.FromResult(
            new ActionExecutedContext(newProgress, [], new object()) { Result = new NoContentResult() }));
        Assert.Equal(22_000_000, tracker.GetResumeTicks(f.UserA.Id, virtualMovie.Id));
    }

    [Fact]
    public void AuthorizationEnforcesCallerIdentityCrossUserDenialAndHiddenNativeProtection()
    {
        using var f = new Fixture();
        var movie = f.VirtualMovie("tt0110912");
        var hiddenNative = new FolderHiddenMovie
        {
            Id = Guid.NewGuid(),
            Name = "Hidden",
            ProviderIds = new() { ["Imdb"] = "tt9999999" }
        };
        f.LibraryItems[hiddenNative.Id] = hiddenNative;

        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        tracker.SaveResumeItem(f.UserB.Id, movie, 10_000_000);
        f.SetNativeUserData(f.UserA.Id, hiddenNative.Id, new UserItemData { Key = "hidden", PlaybackPositionTicks = 9_000_000 });

        var manager = f.CreateManager(tracker);

        // Unauthenticated caller -> 401.
        var anonController = f.CreateHomeController(null, tracker, manager);
        Assert.IsType<UnauthorizedResult>(anonController.RemoveFromContinueWatching(movie.Id, f.UserB.Id));
        Assert.Equal(10_000_000, tracker.GetResumeTicks(f.UserB.Id, movie.Id));

        // Non-admin User A targeting User B -> 403 and User B untouched.
        var userAController = f.CreateHomeController(f.UserA, tracker, manager);
        Assert.IsType<ForbidResult>(userAController.RemoveFromContinueWatching(movie.Id, f.UserB.Id));
        Assert.Equal(10_000_000, tracker.GetResumeTicks(f.UserB.Id, movie.Id));

        // Hidden native item -> 204 (no existence oracle) and native UserData is NOT mutated.
        Assert.IsType<NoContentResult>(userAController.RemoveFromContinueWatching(hiddenNative.Id, f.UserA.Id));
        Assert.Equal(9_000_000, f.GetNativeUserData(f.UserA.Id, hiddenNative.Id).PlaybackPositionTicks);

        // Admin targeting User B -> 204 and clears User B.
        var adminController = f.CreateHomeController(f.Admin, tracker, manager);
        Assert.IsType<NoContentResult>(adminController.RemoveFromContinueWatching(movie.Id, f.UserB.Id));
        Assert.Equal(0, tracker.GetResumeTicks(f.UserB.Id, movie.Id));
    }

    [Fact]
    public async Task RemoveFromNextUpPersistsPerUserFiltersNextUpAndUnhidesOnPlaybackStart()
    {
        using var f = new Fixture();
        var seriesId = Guid.NewGuid();
        var episode = new VisibleEpisode
        {
            Id = Guid.NewGuid(),
            Name = "Earn Another Day",
            SeriesId = seriesId,
            SeriesName = "Dutton Ranch",
            ParentIndexNumber = 1,
            IndexNumber = 2,
            RunTimeTicks = 30_000_000
        };
        f.LibraryItems[episode.Id] = episode;

        var store = new UserPreferenceStore(f.Root, NullLogger<UserPreferenceStore>.Instance);
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var controller = f.CreateHomeController(f.UserA, tracker, f.CreateManager(tracker), store);

        Assert.IsType<NoContentResult>(controller.RemoveFromNextUp(episode.Id, f.UserA.Id));

        // Persisted for User A across reload; User B unaffected.
        var reloadedStore = new UserPreferenceStore(f.Root, NullLogger<UserPreferenceStore>.Instance);
        Assert.Contains(episode.Id, reloadedStore.Get(f.UserA.Id).HiddenNextUpIds);
        Assert.Contains(seriesId, reloadedStore.Get(f.UserA.Id).HiddenNextUpIds);
        Assert.Empty(reloadedStore.Get(f.UserB.Id).HiddenNextUpIds);

        var otherEpisode = new BaseItemDto { Id = Guid.NewGuid(), SeriesId = Guid.NewGuid(), Name = "Other Show S1E1" };
        var hiddenDto = new BaseItemDto { Id = episode.Id, SeriesId = seriesId, Name = episode.Name };
        var seasonFilter = new SeasonEpisodeFilter(
            f.Cache, f.Library, f.Users, null!, null!, null!, f.Guard(),
            NullLogger<SeasonEpisodeFilter>.Instance, preferenceStore: store);

        // User A Next Up filters out hidden show even when enableResumable=false.
        var nextUpUserA = f.ActionContext(f.UserA, "TvShows", "GetNextUp", new()
        {
            ["userId"] = f.UserA.Id,
            ["enableResumable"] = false
        });
        ActionExecutedContext? executedA = null;
        await seasonFilter.OnActionExecutionAsync(nextUpUserA, () =>
        {
            executedA = new ActionExecutedContext(nextUpUserA, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>([hiddenDto, otherEpisode]) { TotalRecordCount = 2 })
            };
            return Task.FromResult(executedA);
        });
        var resultA = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(executedA!.Result).Value);
        Assert.Single(resultA.Items);
        Assert.Equal(otherEpisode.Id, resultA.Items[0].Id);
        Assert.Equal(1, resultA.TotalRecordCount);

        // User B Next Up still receives both items.
        var nextUpUserB = f.ActionContext(f.UserB, "TvShows", "GetNextUp", new()
        {
            ["userId"] = f.UserB.Id,
            ["enableResumable"] = false
        });
        ActionExecutedContext? executedB = null;
        await seasonFilter.OnActionExecutionAsync(nextUpUserB, () =>
        {
            executedB = new ActionExecutedContext(nextUpUserB, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>([hiddenDto, otherEpisode]) { TotalRecordCount = 2 })
            };
            return Task.FromResult(executedB);
        });
        var resultB = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(executedB!.Result).Value);
        Assert.Equal(2, resultB.Items.Count);

        // Playing an episode of the series again automatically un-hides it from Next Up.
        var progressFilter = new VirtualPlaybackProgressFilter(
            f.Cache, tracker, NullLogger<VirtualPlaybackProgressFilter>.Instance,
            f.Guard(), f.Library, f.Users, f.UserData, preferenceStore: store);
        var playStart = f.ActionContext(f.UserA, "Playstate", "ReportPlaybackStart", new()
        {
            ["info"] = new PlaybackStartInfo { ItemId = episode.Id, PositionTicks = 0 }
        });
        await progressFilter.OnActionExecutionAsync(playStart, () => Task.FromResult(
            new ActionExecutedContext(playStart, [], new object()) { Result = new NoContentResult() }));

        Assert.Empty(store.Get(f.UserA.Id).HiddenNextUpIds);
    }

    [Fact]
    public void RemoveFromNextUpEnforcesAuthorizationAndHiddenNativeProtection()
    {
        using var f = new Fixture();
        var hiddenEpisode = new FolderHiddenEpisode
        {
            Id = Guid.NewGuid(),
            Name = "Hidden Ep",
            SeriesId = Guid.NewGuid()
        };
        f.LibraryItems[hiddenEpisode.Id] = hiddenEpisode;

        var store = new UserPreferenceStore(f.Root, NullLogger<UserPreferenceStore>.Instance);
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var manager = f.CreateManager(tracker);

        Assert.IsType<UnauthorizedResult>(f.CreateHomeController(null, tracker, manager, store).RemoveFromNextUp(hiddenEpisode.Id, f.UserA.Id));
        Assert.IsType<ForbidResult>(f.CreateHomeController(f.UserA, tracker, manager, store).RemoveFromNextUp(hiddenEpisode.Id, f.UserB.Id));

        // Hidden native item -> 204 without writing to UserPreferenceStore.
        Assert.IsType<NoContentResult>(f.CreateHomeController(f.UserA, tracker, manager, store).RemoveFromNextUp(hiddenEpisode.Id, f.UserA.Id));
        Assert.Empty(store.Get(f.UserA.Id).HiddenNextUpIds);

        // POST Hide endpoints return 404 for hidden native items without mutating UserPreferenceStore.
        Assert.IsType<NotFoundObjectResult>(f.CreateHomeController(f.UserA, tracker, manager, store).HideFromContinueWatching(hiddenEpisode.Id, f.UserA.Id));
        Assert.IsType<NotFoundObjectResult>(f.CreateHomeController(f.UserA, tracker, manager, store).HideFromNextUp(hiddenEpisode.Id, f.UserA.Id));
        Assert.Empty(store.Get(f.UserA.Id).HiddenContinueWatchingIds);
        Assert.Empty(store.Get(f.UserA.Id).HiddenNextUpIds);
    }

    [Fact]
    public async Task PostHideEndpointsFilterResumeNextUpAndHomeScreenSectionsNonDestructivelyAndAutoUnhideOnPlaybackStart()
    {
        using var f = new Fixture();
        var cwSeriesId = Guid.NewGuid();
        var cwEpisode = new VisibleEpisode
        {
            Id = Guid.NewGuid(),
            Name = "Smallville S10E03",
            SeriesId = cwSeriesId,
            SeriesName = "Smallville",
            ParentIndexNumber = 10,
            IndexNumber = 3,
            RunTimeTicks = 25_000_000
        };
        var nextUpSeriesId = Guid.NewGuid();
        var nextUpEpisode = new VisibleEpisode
        {
            Id = Guid.NewGuid(),
            Name = "Dutton Ranch S1E2",
            SeriesId = nextUpSeriesId,
            SeriesName = "Dutton Ranch",
            ParentIndexNumber = 1,
            IndexNumber = 2,
            RunTimeTicks = 30_000_000
        };
        f.LibraryItems[cwEpisode.Id] = cwEpisode;
        f.LibraryItems[nextUpEpisode.Id] = nextUpEpisode;
        f.SetNativeUserData(f.UserA.Id, cwEpisode.Id, new UserItemData { Key = "cw", PlaybackPositionTicks = 12_000_000 });

        var store = new UserPreferenceStore(f.Root, NullLogger<UserPreferenceStore>.Instance);
        var tracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var controller = f.CreateHomeController(f.UserA, tracker, f.CreateManager(tracker), store);

        Assert.IsType<OkObjectResult>(controller.HideFromContinueWatching(cwEpisode.Id, f.UserA.Id));
        Assert.IsType<OkObjectResult>(controller.HideFromNextUp(nextUpEpisode.Id, f.UserA.Id));

        // Non-destructive: native playback position is preserved while hidden from Continue Watching.
        Assert.Equal(12_000_000, f.GetNativeUserData(f.UserA.Id, cwEpisode.Id).PlaybackPositionTicks);

        var reloaded = new UserPreferenceStore(f.Root, NullLogger<UserPreferenceStore>.Instance);
        Assert.Contains(cwEpisode.Id, reloaded.Get(f.UserA.Id).HiddenContinueWatchingIds);
        Assert.Contains(nextUpSeriesId, reloaded.Get(f.UserA.Id).HiddenNextUpIds);
        Assert.Empty(reloaded.Get(f.UserB.Id).HiddenContinueWatchingIds);
        Assert.Empty(reloaded.Get(f.UserB.Id).HiddenNextUpIds);

        var otherDto = new BaseItemDto { Id = Guid.NewGuid(), SeriesId = Guid.NewGuid(), Name = "Other", UserData = new UserItemDataDto { Key = "other", PlaybackPositionTicks = 5_000_000 } };
        var cwDto = new BaseItemDto { Id = cwEpisode.Id, SeriesId = cwSeriesId, Name = cwEpisode.Name, UserData = new UserItemDataDto { Key = "cw", PlaybackPositionTicks = 12_000_000 } };
        var nextUpDto = new BaseItemDto { Id = nextUpEpisode.Id, SeriesId = nextUpSeriesId, Name = nextUpEpisode.Name };

        var visibilityFilter = new HomeRowVisibilityFilter(store, f.Guard());

        // 1. Native Items.GetResumeItems strips hidden CW item for User A, keeps for User B.
        var resumeA = f.ActionContext(f.UserA, "Items", "GetResumeItems", new() { ["userId"] = f.UserA.Id });
        ActionExecutedContext? execResumeA = null;
        await visibilityFilter.OnActionExecutionAsync(resumeA, () =>
        {
            execResumeA = new ActionExecutedContext(resumeA, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>([cwDto, otherDto]) { TotalRecordCount = 2 })
            };
            return Task.FromResult(execResumeA);
        });
        var resResumeA = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(execResumeA!.Result).Value);
        Assert.Single(resResumeA.Items);
        Assert.Equal(otherDto.Id, resResumeA.Items[0].Id);
        Assert.Equal(1, resResumeA.TotalRecordCount);

        var resumeB = f.ActionContext(f.UserB, "Items", "GetResumeItems", new() { ["userId"] = f.UserB.Id });
        ActionExecutedContext? execResumeB = null;
        await visibilityFilter.OnActionExecutionAsync(resumeB, () =>
        {
            execResumeB = new ActionExecutedContext(resumeB, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>([cwDto, otherDto]) { TotalRecordCount = 2 })
            };
            return Task.FromResult(execResumeB);
        });
        Assert.Equal(2, Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(execResumeB!.Result).Value).Items.Count);

        // 2. Home Screen Sections combined ContinueWatchingNextUp row strips both scoped hides without cross-hiding.
        var hssMixed = f.ActionContext(f.UserA, "HomeScreen", "GetSectionContent", new() { ["sectionType"] = "ContinueWatchingNextUp" });
        ActionExecutedContext? execMixed = null;
        await visibilityFilter.OnActionExecutionAsync(hssMixed, () =>
        {
            execMixed = new ActionExecutedContext(hssMixed, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>([cwDto, nextUpDto, otherDto]) { TotalRecordCount = 3 })
            };
            return Task.FromResult(execMixed);
        });
        var resMixed = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(execMixed!.Result).Value);
        Assert.Single(resMixed.Items);
        Assert.Equal(otherDto.Id, resMixed.Items[0].Id);

        // 3. Single-series TvShows.GetNextUp (series Play button) is NOT blocked by global Next Up hide.
        var seriesNextUp = f.ActionContext(f.UserA, "TvShows", "GetNextUp", new() { ["userId"] = f.UserA.Id, ["seriesId"] = nextUpSeriesId });
        ActionExecutedContext? execSeriesNextUp = null;
        await visibilityFilter.OnActionExecutionAsync(seriesNextUp, () =>
        {
            execSeriesNextUp = new ActionExecutedContext(seriesNextUp, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>([nextUpDto]) { TotalRecordCount = 1 })
            };
            return Task.FromResult(execSeriesNextUp);
        });
        Assert.Single(Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(execSeriesNextUp!.Result).Value).Items);

        // 4. PlaybackStartEventArgs consumer automatically un-hides both on replay from any client,
        // including clearing a hidden sibling episode (e.g. S1E2) when playing another episode (S1E1) of the same series.
        var earlierEpisode = new VisibleEpisode
        {
            Id = Guid.NewGuid(),
            Name = "Dutton Ranch S1E1",
            SeriesId = nextUpSeriesId,
            SeriesName = "Dutton Ranch",
            ParentIndexNumber = 1,
            IndexNumber = 1,
            RunTimeTicks = 30_000_000
        };
        f.LibraryItems[earlierEpisode.Id] = earlierEpisode;
        var consumer = new HomeRowPlaybackStartConsumer(store, tracker, f.Library, NullLogger<HomeRowPlaybackStartConsumer>.Instance);
        await consumer.OnEvent(new PlaybackStartEventArgs { Item = cwEpisode, Users = [f.UserA] });
        await consumer.OnEvent(new PlaybackStartEventArgs { Item = earlierEpisode, Users = [f.UserA] });
        Assert.Empty(store.Get(f.UserA.Id).HiddenContinueWatchingIds);
        Assert.Empty(store.Get(f.UserA.Id).HiddenNextUpIds);
    }

    private sealed class VisibleMovie : Movie
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class VisibleEpisode : Episode
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class FolderHiddenMovie : Movie
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => false;
    }

    private sealed class FolderHiddenEpisode : Episode
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => false;
    }

    private sealed class TestPlugin(IApplicationPaths paths, IXmlSerializer serializer, PluginConfiguration config)
        : MediarowPlugin(paths, serializer, NullLogger<MediarowPlugin>.Instance)
    {
        public void SetConfig() => Configuration = config;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly MediarowPlugin? _original = MediarowPlugin.Instance;
        public readonly string Root = Path.Combine(Path.GetTempPath(), "mediarow-cw-remove-" + Guid.NewGuid().ToString("N"));
        public readonly MemoryCache Memory = new(new MemoryCacheOptions());
        public readonly User UserA = new("user-a", "test", "test") { Id = Guid.NewGuid() };
        public readonly User UserB = new("user-b", "test", "test") { Id = Guid.NewGuid() };
        public readonly User Admin = new("admin", "test", "test") { Id = Guid.NewGuid() };
        public readonly PluginConfiguration Config = new() { StreamProvider = StreamProvider.Direct, HomeRowContentCategories = ["Movies", "Series"] };
        public readonly IApplicationPaths Paths;
        public readonly DynamicItemCache Cache;
        public readonly Dictionary<Guid, BaseItem> LibraryItems = new();
        private readonly Dictionary<(Guid UserId, Guid ItemId), UserItemData> _nativeData = new();
        public int SaveUserDataCalls;
        public UserDataSaveReason? LastSaveReason;
        public readonly ILibraryManager Library;
        public readonly IUserManager Users;
        public readonly IUserDataManager UserData;

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Paths = Proxy<IApplicationPaths>.Create((_, _) => Root);
            new TestPlugin(Paths, Proxy<IXmlSerializer>.Create((_, _) => null), Config).SetConfig();
            UserA.SetPermission(PermissionKind.EnableAllFolders, true);
            UserB.SetPermission(PermissionKind.EnableAllFolders, true);
            Admin.SetPermission(PermissionKind.EnableAllFolders, true);
            Admin.SetPermission(PermissionKind.IsAdministrator, true);
            Cache = new(Memory, NullLogger<DynamicItemCache>.Instance);

            Users = Proxy<IUserManager>.Create((method, args) => method.Name == "GetUserById"
                ? (Guid)args![0]! switch
                {
                    var id when id == UserA.Id => UserA,
                    var id when id == UserB.Id => UserB,
                    var id when id == Admin.Id => Admin,
                    _ => null
                }
                : null);

            Library = Proxy<ILibraryManager>.Create((method, args) => method.Name switch
            {
                "GetItemById" => LibraryItems.GetValueOrDefault((Guid)args![0]!),
                "GetItemsResult" => QueryLibrary((InternalItemsQuery)args![0]!),
                "GetItemList" => QueryLibrary((InternalItemsQuery)args![0]!).Items.ToList(),
                _ => null
            });

            UserData = Proxy<IUserDataManager>.Create((method, args) => method.Name switch
            {
                "GetUserData" => GetNativeUserData(((User)args![0]!).Id, ((BaseItem)args[1]!).Id),
                "SaveUserData" => RecordSave((User)args![0]!, (BaseItem)args[1]!, (UserItemData)args[2]!, (UserDataSaveReason)args[3]!),
                _ => null
            });
        }

        private QueryResult<BaseItem> QueryLibrary(InternalItemsQuery query)
        {
            IEnumerable<BaseItem> matches = LibraryItems.Values;
            if (query.HasAnyProviderId is { Count: > 0 } providers)
            {
                matches = matches.Where(item => providers.Any(pair =>
                    item.ProviderIds != null &&
                    item.ProviderIds.TryGetValue(pair.Key, out var value) &&
                    string.Equals(value, pair.Value, StringComparison.OrdinalIgnoreCase)));
            }

            if (query.ParentId != Guid.Empty)
            {
                matches = matches.Where(item => item is Episode ep && ep.SeriesId == query.ParentId);
            }

            return new QueryResult<BaseItem>(matches.ToArray());
        }

        private object? RecordSave(User user, BaseItem item, UserItemData data, UserDataSaveReason reason)
        {
            SaveUserDataCalls++;
            LastSaveReason = reason;
            _nativeData[(user.Id, item.Id)] = data;
            return null;
        }

        public void SetNativeUserData(Guid userId, Guid itemId, UserItemData data) => _nativeData[(userId, itemId)] = data;

        public UserItemData GetNativeUserData(Guid userId, Guid itemId)
        {
            if (!_nativeData.TryGetValue((userId, itemId), out var data))
            {
                data = new UserItemData { Key = itemId.ToString("N") };
                _nativeData[(userId, itemId)] = data;
            }
            return data;
        }

        public BaseItemDto VirtualMovie(string imdbId) => new()
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Movie,
            Name = "Test Movie",
            OfficialRating = "PG-13",
            RunTimeTicks = 80_000_000,
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Mediarow"] = "virtual",
                ["Imdb"] = imdbId
            }
        };

        public UserPermissionGuard Guard() => new(
            Users, Library,
            Proxy<ILocalizationManager>.Create((_, _) => new ParentalRatingScore(10, null)),
            Cache, Memory);

        public HomeSectionManager CreateManager(VirtualResumeTracker tracker)
        {
            var manager = new HomeSectionManager(Memory, NullLogger<HomeSectionManager>.Instance);
            manager.Register(new VirtualContinueWatchingSection(
                Cache, tracker,
                new HomeSectionDefinition { Id = "Mediarow_ContinueWatching", DisplayTitle = "Continue Watching", Enabled = true, Limit = 20 }));
            return manager;
        }

        public MediarowHomeController CreateHomeController(User? caller, VirtualResumeTracker tracker, HomeSectionManager manager, UserPreferenceStore? preferenceStore = null)
        {
            var store = preferenceStore ?? new UserPreferenceStore(Root, NullLogger<UserPreferenceStore>.Instance);
            var preferences = new UserPreferenceFilter(store, new EmptyWatchedLookup());
            var bootstrapper = new HomeSectionBootstrapper(manager, null!, Cache, tracker, NullLogger<HomeSectionBootstrapper>.Instance);
            var principal = caller == null
                ? new ClaimsPrincipal(new ClaimsIdentity())
                : new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, caller.Id.ToString())], "test"));
            return new MediarowHomeController(
                manager, store, preferences, bootstrapper, Guard(), Cache, tracker, null!,
                Library, Users, UserData, persistenceService: null)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = principal }
                }
            };
        }

        public ActionExecutingContext ActionContext(User caller, string controller, string action, Dictionary<string, object?> args)
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, caller.Id.ToString())], "test"));
            return new ActionExecutingContext(
                new ActionContext(
                    new DefaultHttpContext { User = principal },
                    new RouteData(),
                    new ControllerActionDescriptor { ControllerName = controller, ActionName = action }),
                [], args, new object());
        }

        public void Dispose()
        {
            typeof(MediarowPlugin).GetProperty(nameof(MediarowPlugin.Instance))!.SetValue(null, _original);
            Memory.Dispose();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }

        private sealed class EmptyWatchedLookup : IWatchedTitleLookup
        {
            public IReadOnlySet<Guid> GetWatchedItemIds(Guid userId, IReadOnlyList<BaseItemDto> items) => new HashSet<Guid>();
        }
    }

    [Fact]
    public void HomeRowOrphanPruneService_RemovesDeletedIdsAcrossAllUsersWithoutTouchingSurvivingEntries()
    {
        using var env = new Fixture();
        var store = new UserPreferenceStore(env.Root, NullLogger<UserPreferenceStore>.Instance);
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var deletedEp = Guid.NewGuid();
        var deletedSeries = Guid.NewGuid();
        var keptEp = Guid.NewGuid();

        store.HideContinueWatching(aliceId, [deletedEp, keptEp]);
        store.HideNextUp(aliceId, [deletedSeries, keptEp]);
        store.HideContinueWatching(bobId, [deletedEp]);
        store.HideNextUp(bobId, [deletedSeries]);

        var pruneService = new HomeRowOrphanPruneService(env.Library, store, NullLogger<HomeRowOrphanPruneService>.Instance);
        pruneService.EnqueueRemoved(deletedEp);
        pruneService.EnqueueRemoved(deletedSeries);
        pruneService.RunPass();

        var alicePrefs = store.Get(aliceId);
        Assert.Equal([keptEp], alicePrefs.HiddenContinueWatchingIds);
        Assert.Equal([keptEp], alicePrefs.HiddenNextUpIds);

        var bobPrefs = store.Get(bobId);
        Assert.Empty(bobPrefs.HiddenContinueWatchingIds);
        Assert.Empty(bobPrefs.HiddenNextUpIds);
    }

    [Fact]
    public async Task HomeRowVisibilityFilter_SetsNoStoreCacheControlAndFiltersIsResumableItemsQuery()
    {
        using var env = new Fixture();
        var store = new UserPreferenceStore(env.Root, NullLogger<UserPreferenceStore>.Instance);
        var filter = new HomeRowVisibilityFilter(store, env.Guard());

        var hiddenMovie = new BaseItemDto { Id = Guid.NewGuid(), Name = "Hidden CW", Type = BaseItemKind.Movie };
        var visibleMovie = new BaseItemDto { Id = Guid.NewGuid(), Name = "Visible CW", Type = BaseItemKind.Movie };

        // Even before any item is hidden, Continue Watching sets Cache-Control: no-store so refreshes are never stale.
        var initialCtx = env.ActionContext(env.UserA, "Items", "GetResumeItems", new() { ["userId"] = env.UserA.Id });
        await filter.OnActionExecutionAsync(initialCtx, () => Task.FromResult(
            new ActionExecutedContext(initialCtx, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>([hiddenMovie, visibleMovie]))
            }));
        Assert.Equal("no-store", initialCtx.HttpContext.Response.Headers.CacheControl.ToString());

        // After hiding, Items.GetItems with Filters=IsResumable also strips the hidden item.
        store.HideContinueWatching(env.UserA.Id, [hiddenMovie.Id]);
        var resumableCtx = env.ActionContext(env.UserA, "Items", "GetItems", new()
        {
            ["userId"] = env.UserA.Id,
            ["filters"] = new[] { ItemFilter.IsResumable }
        });
        ActionExecutedContext? executed = null;
        await filter.OnActionExecutionAsync(resumableCtx, () =>
        {
            executed = new ActionExecutedContext(resumableCtx, [], new object())
            {
                Result = new OkObjectResult(new QueryResult<BaseItemDto>([hiddenMovie, visibleMovie]))
            };
            return Task.FromResult(executed);
        });

        Assert.Equal("no-store", resumableCtx.HttpContext.Response.Headers.CacheControl.ToString());
        var result = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(executed!.Result).Value);
        Assert.Equal([visibleMovie.Id], result.Items.Select(i => i.Id).ToArray());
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
