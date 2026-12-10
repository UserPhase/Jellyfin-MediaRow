using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Jellyfin.Plugin.Mediarow.Tests.AioStreamsPlaybackTests;

namespace Jellyfin.Plugin.Mediarow.Tests;

[Collection("FinalAuditRegression")]
public sealed class CredentialAndSecretHygieneTests : IDisposable
{
    private readonly MediarowPlugin? _originalPlugin = MediarowPlugin.Instance;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mediarow-p5-hygiene-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task OpenSubtitlesClient_DoesNotReadOtherPluginCredentialsByDefaultAndPrefersOwnCredentials()
    {
        Directory.CreateDirectory(_root);
        // Place a canary Jellyfin.Plugin.OpenSubtitles.xml on disk.
        await File.WriteAllTextAsync(
            Path.Combine(_root, "Jellyfin.Plugin.OpenSubtitles.xml"),
            "<PluginConfiguration><Username>CANARY_OS_USER</Username><Password>CANARY_OS_PASS</Password></PluginConfiguration>");

        var config = new PluginConfiguration
        {
            OpenSubtitlesApiKey = "CANARY_OS_API_KEY"
        };
        Assert.False(config.UseJellyfinOpenSubtitlesCredentials);
        InstallPluginConfig(config);

        var capturedBodies = new List<string>();
        var loginCalls = 0;
        using var handler = new StubHandler(async request =>
        {
            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync();
            capturedBodies.Add(body);
            if (request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal))
            {
                loginCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"token":"tok-1"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json")
            };
        });

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var logger = new CapturingLogger<OpenSubtitlesClient>();
        var paths = Proxy<IApplicationPaths>.Create((_, _) => _root);
        var client = new OpenSubtitlesClient(
            Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(handler, disposeHandler: false)),
            memory,
            paths,
            logger);

        // Default config must NOT read Jellyfin.Plugin.OpenSubtitles.xml or attempt login with CANARY_OS_USER.
        await client.SearchMovieSubtitlesAsync("tt1234567", ["en"]);
        Assert.Equal(0, loginCalls);
        Assert.DoesNotContain(capturedBodies, b => b.Contains("CANARY_OS_USER", StringComparison.Ordinal) || b.Contains("CANARY_OS_PASS", StringComparison.Ordinal));

        // Mediarow's own credentials are used when configured (and never leak to logs).
        config.OpenSubtitlesUsername = "CANARY_OWN_OS_USER";
        config.OpenSubtitlesPassword = "CANARY_OWN_OS_PASS";
        await client.SearchMovieSubtitlesAsync("tt7654321", ["en"]);
        Assert.Equal(1, loginCalls);
        Assert.Contains(capturedBodies, b => b.Contains("CANARY_OWN_OS_USER", StringComparison.Ordinal));
        Assert.DoesNotContain(capturedBodies, b => b.Contains("CANARY_OS_USER", StringComparison.Ordinal));
        Assert.DoesNotContain("CANARY_", logger.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LogsAndErrors_NeverEmitSignedStreamUrlsAddonTokensOrApiKeys()
    {
        var config = new PluginConfiguration
        {
            Enabled = true,
            StremioCatalogUrl = "https://meta.example/CANARY_STREMIO_SECRET/manifest.json",
            TmdbApiKey = "CANARY_TMDB_KEY",
            EmbedarrUrl = "https://embedarr.example/CANARY_EMBEDARR_PATH",
            EmbedarrApiKey = "CANARY_EMBEDARR_KEY"
        };
        InstallPluginConfig(config);

        using var memory = new MemoryCache(new MemoryCacheOptions());

        // 1. DynamicItemCache.StoreAIOStreamsMapping must not log signed stream URLs.
        var cacheLogger = new CapturingLogger<DynamicItemCache>();
        var cache = new DynamicItemCache(memory, cacheLogger);
        cache.StoreAIOStreamsMapping("src-1", Guid.NewGuid(), "https://cdn.example/dl/CANARY_SIGNED_STREAM_TOKEN/movie.mkv");
        Assert.DoesNotContain("CANARY_SIGNED_STREAM_TOKEN", cacheLogger.AllText, StringComparison.Ordinal);

        // 2. HlsProbeService must not log one-time tokens or signed URLs (neither on skip nor on failure).
        var hlsLogger = new CapturingLogger<HlsProbeService>();
        using var failingHandler = new StubHandler(req =>
            throw new HttpRequestException($"Failed to connect to {req.RequestUri}"));
        var hlsService = new HlsProbeService(
            Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(failingHandler, disposeHandler: false)),
            memory,
            hlsLogger);
        await hlsService.GetHlsDurationTicksAsync("https://cdn.example/master.m3u8?token=CANARY_HLS_TOKEN");
        await hlsService.GetHlsDurationTicksAsync("https://cdn.example/CANARY_HLS_PATH/master.m3u8");
        Assert.DoesNotContain("CANARY_HLS_TOKEN", hlsLogger.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("CANARY_HLS_PATH", hlsLogger.AllText, StringComparison.Ordinal);

        // 3. StremioCatalogProvider must not log token-bearing StremioCatalogUrl in debug or error logs.
        var stremioLogger = new CapturingLogger<StremioCatalogProvider>();
        var stremio = new StremioCatalogProvider(
            Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(failingHandler, disposeHandler: false)),
            memory,
            stremioLogger);
        await stremio.SearchMoviesAsync("matrix", 5);
        Assert.DoesNotContain("CANARY_STREMIO_SECRET", stremioLogger.AllText, StringComparison.Ordinal);

        // 4. TmdbClient must not log TMDB API key when HTTP requests throw.
        var tmdbLogger = new CapturingLogger<TmdbClient>();
        var tmdb = new TmdbClient(
            Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(failingHandler, disposeHandler: false)),
            memory,
            tmdbLogger);
        await tmdb.SearchMoviesAsync("matrix");
        Assert.DoesNotContain("CANARY_TMDB_KEY", tmdbLogger.AllText, StringComparison.Ordinal);

        // 5. EmbedarrClient must not log signed stream URLs, raw error bodies, or EmbedarrUrl in logs or returned Error.
        var embedarrLogger = new CapturingLogger<EmbedarrClient>();
        var embedarrFail = new EmbedarrClient(
            Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(failingHandler, disposeHandler: false)),
            embedarrLogger);
        var failedResp = await embedarrFail.AddMovieAsync("tt1234567");
        Assert.DoesNotContain("CANARY_EMBEDARR_PATH", failedResp?.Error ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("CANARY_EMBEDARR_PATH", embedarrLogger.AllText, StringComparison.Ordinal);

        using var embedarrOkHandler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"url":"https://stream.example/CANARY_SIGNED_STREAM_TOKEN/video.m3u8"}""", Encoding.UTF8, "application/json")
        }));
        var embedarrOk = new EmbedarrClient(
            Proxy<IHttpClientFactory>.Create((_, _) => new HttpClient(embedarrOkHandler, disposeHandler: false)),
            embedarrLogger);
        await embedarrOk.GetMovieStreamUrlAsync("tt1234567");
        Assert.DoesNotContain("CANARY_SIGNED_STREAM_TOKEN", embedarrLogger.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public void VirtualResumeTracker_StripsMediaSourcesAndPathBeforePersistingToDisk()
    {
        Directory.CreateDirectory(_root);
        var paths = Proxy<IApplicationPaths>.Create((_, _) => _root);
        var tracker = new VirtualResumeTracker(paths, NullLogger<VirtualResumeTracker>.Instance);

        var userId = Guid.NewGuid();
        var episode = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "Episode 1",
            Type = BaseItemKind.Episode,
            Path = "https://direct.example/CANARY_DIRECT_TOKEN/ep1.m3u8",
            MediaSources =
            [
                new MediaSourceInfo
                {
                    Id = "src1",
                    Name = "SUB",
                    Path = "https://direct.example/CANARY_DIRECT_TOKEN/ep1-sub.m3u8"
                }
            ]
        };

        tracker.SaveResumeItem(userId, episode, 600_000_000L);

        var stateFile = Path.Combine(_root, "Jellyfin.Plugin.Mediarow", "virtual-resume-state.json");
        Assert.True(File.Exists(stateFile));
        var onDisk = File.ReadAllText(stateFile);
        Assert.DoesNotContain("CANARY_DIRECT_TOKEN", onDisk, StringComparison.Ordinal);

        var snapshot = Assert.Single(tracker.GetTrackedItemSnapshots(userId));
        Assert.Null(snapshot.Item.MediaSources);
        Assert.Null(snapshot.Item.Path);
    }

    [Fact]
    public async Task MediarowController_ResolvePlaybackItem_DoesNotLeakRawExceptionMessage()
    {
        var config = new PluginConfiguration
        {
            Enabled = true,
            EnablePersistence = false,
            StreamProvider = StreamProvider.AIOStreams
        };
        InstallPluginConfig(config);

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
        var movie = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "Test Movie",
            Type = BaseItemKind.Movie,
            OfficialRating = "PG",
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1234567" }
        };
        cache.StoreItem(movie);

        var user = new User("viewer", "test", "test") { Id = Guid.NewGuid() };
        user.SetPermission(PermissionKind.EnableAllFolders, true);
        var library = Proxy<ILibraryManager>.Create((method, _) => method.Name switch
        {
            "GetItemById" => null,
            "GetItemsResult" => throw new InvalidOperationException("CANARY_INTERNAL_EXCEPTION_SECRET"),
            "FindByPath" => null,
            _ => throw new NotSupportedException(method.Name)
        });
        var users = Proxy<IUserManager>.Create((method, _) => method.Name == "GetUserById" ? user : throw new NotSupportedException(method.Name));
        var localization = Proxy<ILocalizationManager>.Create((_, _) => new ParentalRatingScore(10, null));
        var guard = new UserPermissionGuard(users, library, localization, cache, memory);
        var persistence = new TestPersistence(library, cache, config);
        var resolver = new PlaybackItemResolver(null!, persistence, library, cache, NullLogger<PlaybackItemResolver>.Instance);
        var controllerLogger = new CapturingLogger<MediarowController>();

        var controller = new MediarowController(
            cache, null!, persistence, null!, controllerLogger, resolver, memory, guard, null, users, library)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, user.Id.ToString())], "test"))
                }
            }
        };

        var result = await controller.ResolvePlaybackItem(movie.Id, CancellationToken.None);
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var serialized = JsonSerializer.Serialize(badRequest.Value);
        Assert.DoesNotContain("CANARY_INTERNAL_EXCEPTION_SECRET", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("CANARY_INTERNAL_EXCEPTION_SECRET", controllerLogger.AllText, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        typeof(MediarowPlugin).GetProperty(nameof(MediarowPlugin.Instance), BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, _originalPlugin);
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void InstallPluginConfig(PluginConfiguration config)
    {
        Directory.CreateDirectory(_root);
        var paths = Proxy<IApplicationPaths>.Create((_, _) => _root);
        new TestPlugin(paths, Proxy<IXmlSerializer>.Create((_, _) => null), config).SetConfig();
    }

    private sealed class TestPlugin(IApplicationPaths paths, IXmlSerializer serializer, PluginConfiguration config)
        : MediarowPlugin(paths, serializer, NullLogger<MediarowPlugin>.Instance)
    {
        public void SetConfig() => Configuration = config;
    }

    private sealed class TestPersistence(ILibraryManager library, DynamicItemCache cache, PluginConfiguration config)
        : PersistenceService(library, cache, NullLogger<PersistenceService>.Instance)
    {
        protected override PluginConfiguration Config => config;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _messages = [];
        public string AllText => string.Join("\n", _messages);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _messages.Add(formatter(state, exception) + (exception == null ? string.Empty : " | " + exception));
        }
    }
}
