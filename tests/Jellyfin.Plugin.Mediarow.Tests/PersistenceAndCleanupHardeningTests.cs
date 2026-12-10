using System.Xml.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.ScheduledTasks;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Jellyfin.Plugin.Mediarow.Tests.AioStreamsPlaybackTests;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class PersistenceAndCleanupHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mediarow-p3-hardening-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("prn", "_prn")]
    [InlineData("Aux.txt", "_Aux.txt")]
    [InlineData("NUL   ", "_NUL")]
    [InlineData("COM1.", "_COM1")]
    [InlineData("LPT9", "_LPT9")]
    [InlineData("...", "Unknown")]
    [InlineData("..", "Unknown")]
    [InlineData("  .hidden.  ", "hidden")]
    [InlineData("../escape/../../secret", "escapesecret")]
    [InlineData("Title\u0000With\u000aControl\u001fChars", "TitleWithControlChars")]
    [InlineData("Multi    Space   Title", "Multi Space Title")]
    public void SanitizeFileName_HardensAdversarialAndReservedNames(string input, string expected)
    {
        Assert.Equal(expected, PersistenceService.SanitizeFileName(input));
    }

    [Fact]
    public void SanitizeFileName_AndFolderPaths_EnforceLengthBoundsAndTrimEmptyProviderTags()
    {
        var longTitle = new string('A', 220);
        Assert.Equal(100, PersistenceService.SanitizeFileName(longTitle).Length);
        Assert.Equal(80, PersistenceService.SanitizeFileName(longTitle, 80).Length);

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var library = Proxy<ILibraryManager>.Create((method, _) => throw new NotSupportedException(method.Name));
        var config = new PluginConfiguration { PersistentLibraryPath = _root };
        var persistence = new TestPersistence(library, cache, config);

        var movieNoProvider = new BaseItemDto { Name = "Film", Type = BaseItemKind.Movie, ProductionYear = 2024 };
        var moviePath = persistence.GetMovieFilePath(movieNoProvider);
        var movieFolderName = Path.GetFileName(Path.GetDirectoryName(moviePath)!);
        Assert.Equal("Film (2024)", movieFolderName);
        Assert.False(movieFolderName.EndsWith(' '));

        var seriesNoProvider = new BaseItemDto { Name = "Show", Type = BaseItemKind.Series, ProductionYear = 2024 };
        var seriesFolderName = Path.GetFileName(persistence.GetSeriesFolderPath(seriesNoProvider));
        Assert.Equal("Show (2024)", seriesFolderName);
        Assert.False(seriesFolderName.EndsWith(' '));

        var longMovie = new BaseItemDto
        {
            Name = longTitle,
            Type = BaseItemKind.Movie,
            ProductionYear = 2024,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1234567" }
        };
        var longMovieFile = Path.GetFileName(persistence.GetMovieFilePath(longMovie));
        Assert.True(longMovieFile.Length < 255);
    }

    [Fact]
    public async Task PersistMovieAndSeries_RefuseOverwritingUnownedNonMarkerStrm()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var library = Proxy<ILibraryManager>.Create((method, _) => method.Name switch
        {
            "GetItemsResult" => new QueryResult<BaseItem>(Array.Empty<BaseItem>()),
            "FindByPath" => null,
            _ => throw new NotSupportedException(method.Name)
        });
        var config = new PluginConfiguration
        {
            PersistentLibraryPath = _root,
            EnablePersistence = true,
            CreateUnreleasedMedia = true,
            StreamProvider = StreamProvider.AIOStreams
        };
        var persistence = new TestPersistence(library, cache, config);

        var movie = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Movie,
            Name = "Collision Film",
            ProductionYear = 2023,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1234567" }
        };
        var movieFile = persistence.GetMovieFilePath(movie);
        Directory.CreateDirectory(Path.GetDirectoryName(movieFile)!);
        await File.WriteAllTextAsync(movieFile, "https://real-media.example/movie.mkv");

        await Assert.ThrowsAsync<InvalidOperationException>(() => persistence.PersistMovieAsync(movie));
        Assert.Equal("https://real-media.example/movie.mkv", await File.ReadAllTextAsync(movieFile));

        // Existing Mediarow marker .strm files remain safely updatable.
        await File.WriteAllTextAsync(movieFile, "mediarow://movie/tt1234567");
        var created = await persistence.PersistMovieAsync(movie);
        Assert.NotNull(created);
        Assert.Equal("mediarow://movie/tt1234567", await File.ReadAllTextAsync(movieFile));

        // Same non-marker overwrite protection for episodes.
        var series = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Series,
            Name = "Collision Show",
            ProductionYear = 2023,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt7654321" }
        };
        cache.StoreEpisodesForSeries(series.Id,
        [
            new BaseItemDto
            {
                Id = Guid.NewGuid(),
                Type = BaseItemKind.Episode,
                Name = "Pilot",
                ParentIndexNumber = 1,
                IndexNumber = 1,
                PremiereDate = DateTime.UtcNow.AddDays(-1)
            }
        ]);
        var seasonDir = Path.Combine(persistence.GetSeriesFolderPath(series), "Season 01");
        Directory.CreateDirectory(seasonDir);
        var episodeFile = Path.Combine(seasonDir, "Collision Show - S01E01 - Pilot.strm");
        await File.WriteAllTextAsync(episodeFile, "https://real-media.example/episode.mkv");

        await Assert.ThrowsAsync<InvalidOperationException>(() => persistence.PersistSeriesAsync(series));
        Assert.Equal("https://real-media.example/episode.mkv", await File.ReadAllTextAsync(episodeFile));
    }

    [Fact]
    public void ValidateWriteTarget_RejectsRootEscapeAndRelativePaths()
    {
        var moviesRoot = Path.Combine(_root, "movies");
        Directory.CreateDirectory(moviesRoot);

        Assert.Throws<InvalidOperationException>(() =>
            PersistenceService.ValidateWriteTarget("relative/root", Path.Combine(moviesRoot, "Film", "Film.strm")));
        Assert.Throws<InvalidOperationException>(() =>
            PersistenceService.ValidateWriteTarget(moviesRoot, Path.Combine(moviesRoot, "..", "escape", "Film.strm")));
        Assert.Throws<InvalidOperationException>(() =>
            PersistenceService.ValidateWriteTarget(moviesRoot, moviesRoot));

        // Valid child path inside root succeeds.
        PersistenceService.ValidateWriteTarget(moviesRoot, Path.Combine(moviesRoot, "Film (2024)", "Film (2024).strm"));
    }

    [Fact]
    public async Task DirectImport_DefersToLibraryScanWhenScanIsRunning()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var scanQueued = 0;
        var library = Proxy<ILibraryManager>.Create((method, _) => method.Name switch
        {
            "get_IsScanRunning" => true,
            "QueueLibraryScan" => QueueScan(),
            _ => throw new NotSupportedException($"Direct import should have deferred while scanning; unexpected call: {method.Name}")
        });
        object? QueueScan() { scanQueued++; return null; }
        var providerManager = Proxy<IProviderManager>.Create((method, _) => throw new NotSupportedException(method.Name));
        var fileSystem = Proxy<IFileSystem>.Create((method, _) => throw new NotSupportedException(method.Name));
        var config = new PluginConfiguration
        {
            PersistentLibraryPath = _root,
            EnablePersistence = true,
            TriggerLibraryScan = true
        };
        var persistence = new TestPersistence(library, cache, config, providerManager, fileSystem);

        var movieFolder = Path.Combine(_root, "movies", "Test (2024) [imdbid-tt1234567]");
        await persistence.AddToLibraryAsync(movieFolder, BaseItemKind.Movie);
        Assert.Equal(1, scanQueued);

        var seriesFolder = Path.Combine(_root, "tv", "Show (2024) [imdbid-tt7654321]");
        var importedEpisodes = await persistence.ImportNewEpisodesAsync(seriesFolder, []);
        Assert.Null(importedEpisodes);
    }

    [Fact]
    public async Task RemoveLockAsync_IgnoresEmptyOrRelativePathsAndUnlocksAbsoluteNfo()
    {
        // Must no-op on empty/relative paths so null season.Path never touches CWD\season.nfo.
        await PersistenceService.RemoveLockAsync(string.Empty);
        await PersistenceService.RemoveLockAsync("season.nfo");

        Directory.CreateDirectory(_root);
        var nfoPath = Path.Combine(_root, "season.nfo");
        await File.WriteAllTextAsync(nfoPath, "<season><title>Season 1</title><lockdata>true</lockdata></season>");

        await PersistenceService.RemoveLockAsync(nfoPath);
        var doc = XDocument.Load(nfoPath);
        Assert.Null(doc.Root!.Element("lockdata"));
        Assert.Equal("Season 1", doc.Root.Element("title")!.Value);
    }

    [Fact]
    public void WatchedItemCleanup_RecoversPartialSeriesDeletionWithoutBreakingUnindexedRefusal()
    {
        var tvRoot = Path.Combine(_root, "tv");
        var titlePath = Path.Combine(tvRoot, "Series");
        var seasonPath = Path.Combine(titlePath, "Season 01");
        Directory.CreateDirectory(seasonPath);

        var first = Path.Combine(seasonPath, "S01E01.strm");
        var firstNfo = Path.Combine(seasonPath, "S01E01.nfo");
        var second = Path.Combine(seasonPath, "S01E02.strm");
        var secondNfo = Path.Combine(seasonPath, "S01E02.nfo");
        var seasonNfo = Path.Combine(seasonPath, "season.nfo");
        var showNfo = Path.Combine(titlePath, "tvshow.nfo");

        // Simulate prior interrupted run where S01E01.strm was deleted before failure, leaving S01E01.nfo and S01E02.*
        File.WriteAllText(firstNfo, "<episodedetails/>");
        File.WriteAllText(second, "mediarow://tv/tt1234/1/2");
        File.WriteAllText(secondNfo, "<episodedetails/>");
        File.WriteAllText(seasonNfo, "<season/>");
        File.WriteAllText(showNfo, "<tvshow/>");

        // Recovery succeeds when missing indexed stream belongs to this title and no longer exists on disk.
        var owned = WatchedItemCleanup.GetOwnedFilesInLibrary(tvRoot, titlePath, isSeries: true, [first, second]);
        Assert.Contains(second, owned);
        Assert.Contains(firstNfo, owned);
        Assert.Contains(secondNfo, owned);
        Assert.Contains(seasonNfo, owned);
        Assert.Contains(showNfo, owned);

        // Missing indexed path pointing outside the title folder is still refused.
        var outside = Path.Combine(_root, "outside", "S01E03.strm");
        Assert.Empty(WatchedItemCleanup.GetOwnedFilesInLibrary(tvRoot, titlePath, isSeries: true, [outside, second]));

        // Unindexed .strm file on disk is still refused.
        var extra = Path.Combine(seasonPath, "Extra.strm");
        File.WriteAllText(extra, "mediarow://tv/tt9999/1/9");
        Assert.Empty(WatchedItemCleanup.GetOwnedFilesInLibrary(tvRoot, titlePath, isSeries: true, [first, second]));
        File.Delete(extra);

        // Deleting finishes cleaning up all remaining files and empty folders.
        WatchedItemCleanup.DeleteOwnedFilesInLibrary(tvRoot, titlePath, isSeries: true, [first, second]);
        Assert.False(Directory.Exists(titlePath));
    }

    [Fact]
    public async Task WatchedItemCleanupTask_AllowsSingleConfiguredTvPathWhenAnimePathUnset()
    {
        var tvRoot = Path.Combine(_root, "tv");
        var titlePath = Path.Combine(tvRoot, "Show");
        var seasonPath = Path.Combine(titlePath, "Season 01");
        Directory.CreateDirectory(seasonPath);

        var stream = Path.Combine(seasonPath, "S01E01.strm");
        await File.WriteAllTextAsync(stream, "mediarow://tv/tt1234567/1/1");
        File.SetLastWriteTimeUtc(stream, DateTime.UtcNow.AddHours(-1));

        var series = new VisibleSeries { Id = Guid.NewGuid(), Path = titlePath, Status = SeriesStatus.Ended };
        var episode = new Episode
        {
            Id = Guid.NewGuid(),
            Path = stream,
            SeriesId = series.Id,
            ParentIndexNumber = 1,
            IndexNumber = 1,
            PremiereDate = DateTime.UtcNow.AddDays(-2)
        };
        var user = new User("viewer", "test", "test");
        var removed = false;
        var library = Proxy<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "get_IsScanRunning" => false,
            "GetItemsResult" => ((InternalItemsQuery)args![0]!).ParentId == series.Id
                ? new QueryResult<BaseItem>([episode])
                : new QueryResult<BaseItem>([series]),
            "DeleteItem" => MarkRemoved(),
            _ => throw new NotSupportedException(method.Name)
        });
        object? MarkRemoved() { removed = true; return null; }

        var users = Proxy<IUserManager>.Create((_, _) => new[] { user });
        var data = Proxy<IUserDataManager>.Create((_, _) => new UserItemData { Key = "k", Played = true });
        var sessions = Proxy<ISessionManager>.Create((_, _) => Array.Empty<SessionInfo>());

        // Only SeriesLibraryPath is configured; AnimeLibraryPath and PersistentLibraryPath are unset.
        var config = new PluginConfiguration
        {
            PersistentLibraryPath = string.Empty,
            SeriesLibraryPath = tvRoot,
            AnimeLibraryPath = string.Empty,
            CleanupCompletedSeries = true
        };
        await new TestWatchedTask(library, users, data, sessions, config)
            .ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.True(removed);
        Assert.False(Directory.Exists(titlePath));

        // When neither TV nor Anime path is configured for CleanupCompletedSeries, validation still throws.
        var invalidConfig = new PluginConfiguration
        {
            PersistentLibraryPath = string.Empty,
            SeriesLibraryPath = string.Empty,
            AnimeLibraryPath = string.Empty,
            CleanupCompletedSeries = true
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TestWatchedTask(library, users, data, sessions, invalidConfig)
                .ExecuteAsync(new Progress<double>(), CancellationToken.None));
    }

    [Fact]
    public async Task UnsavedItemCleanupTask_SerializesConcurrentExecutionsWithRunLock()
    {
        var moviesRoot = Path.Combine(_root, "movies");
        Directory.CreateDirectory(moviesRoot);
        var config = new PluginConfiguration
        {
            MoviesLibraryPath = moviesRoot,
            CleanupUnsavedItems = true
        };
        var activity = new TemporaryItemActivity();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var queryCalls = 0;

        var library = Proxy<ILibraryManager>.Create((method, _) =>
        {
            if (method.Name == "get_IsScanRunning") return false;
            if (method.Name == "GetItemsResult")
            {
                Interlocked.Increment(ref queryCalls);
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
                return new QueryResult<BaseItem>(Array.Empty<BaseItem>());
            }
            throw new NotSupportedException(method.Name);
        });
        var users = Proxy<IUserManager>.Create((_, _) => Array.Empty<User>());
        var data = Proxy<IUserDataManager>.Create((_, _) => new UserItemData { Key = "k" });
        var sessions = Proxy<ISessionManager>.Create((_, _) => Array.Empty<SessionInfo>());

        var task = new TestUnsavedTask(library, users, data, sessions, activity, config);
        var first = Task.Run(() => task.ExecuteAsync(new Progress<double>(), CancellationToken.None));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            // Overlapping execution should exit immediately without re-entering GetItemsResult.
            await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
            Assert.Equal(1, Volatile.Read(ref queryCalls));
        }
        finally
        {
            release.Set();
            await first;
        }

        // After the first run finishes and releases _runLock, a subsequent run proceeds normally.
        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(2, Volatile.Read(ref queryCalls));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class VisibleSeries : Series
    {
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class TestPersistence(
        ILibraryManager library,
        DynamicItemCache cache,
        PluginConfiguration config,
        IProviderManager? providerManager = null,
        IFileSystem? fileSystem = null,
        TemporaryItemActivity? activity = null)
        : PersistenceService(library, cache, NullLogger<PersistenceService>.Instance, providerManager, fileSystem, activity)
    {
        protected override PluginConfiguration Config => config;
    }

    private sealed class TestWatchedTask(
        ILibraryManager library,
        IUserManager users,
        IUserDataManager data,
        ISessionManager sessions,
        PluginConfiguration config)
        : WatchedItemCleanupTask(library, users, data, sessions, NullLogger<WatchedItemCleanupTask>.Instance)
    {
        protected override PluginConfiguration Config => config;
        protected override IReadOnlySet<(int Season, int Episode)>? GetExpectedEpisodes(Series series) =>
            new HashSet<(int, int)> { (1, 1) };
    }

    private sealed class TestUnsavedTask(
        ILibraryManager library,
        IUserManager users,
        IUserDataManager data,
        ISessionManager sessions,
        TemporaryItemActivity activity,
        PluginConfiguration config)
        : UnsavedItemCleanupTask(library, users, data, sessions, activity, NullLogger<UnsavedItemCleanupTask>.Instance)
    {
        protected override PluginConfiguration Config => config;
    }
}
