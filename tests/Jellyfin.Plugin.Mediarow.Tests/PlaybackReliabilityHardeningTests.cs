using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

public sealed class PlaybackReliabilityHardeningTests
{
    [Fact]
    public void OutboundHttpSecurity_AllowsAdminTrustedPrivateProxyHostsWhileAlwaysBlockingMetadataAndUnlistedPrivates()
    {
        var prevPlugin = MediarowPlugin.Instance;
        try
        {
            InstallPluginConfig(new PluginConfiguration
            {
                Enabled = true,
                AIOStreamsUrl = "http://192.168.1.50:3000/E2_test/manifest.json",
                AllowConfiguredAioStreamsOrigin = true,
                TrustedStreamProxyHosts = "10.0.0.25, stremthru:8080, https://100.64.10.5:8888, 169.254.169.254"
            });

            // Admin-configured AIOStreams origin + trusted LAN/Docker/Tailscale entries succeed.
            Assert.True(OutboundHttpSecurity.TryValidateUri("http://192.168.1.50:3000/proxy/video.mkv", out _));
            Assert.True(OutboundHttpSecurity.TryValidateUri("http://10.0.0.25:8888/stream.mkv", out _));
            Assert.True(OutboundHttpSecurity.TryValidateUri("https://100.64.10.5:8888/media.m3u8", out _));
            Assert.True(OutboundHttpSecurity.IsTrustedPrivateHost("stremthru", 8080));
            Assert.False(OutboundHttpSecurity.IsTrustedPrivateHost("stremthru", 9090));

            // Different port on AIOStreams origin or unlisted private IPs remain blocked.
            Assert.False(OutboundHttpSecurity.TryValidateUri("http://192.168.1.50:8096/System/Info", out _));
            Assert.False(OutboundHttpSecurity.TryValidateUri("http://192.168.1.99:8080/video.mkv", out _));
            Assert.False(OutboundHttpSecurity.TryValidateUri("http://172.18.0.4/video.mkv", out _));

            // Cloud metadata / link-local addresses stay ALWAYS blocked even if listed in TrustedStreamProxyHosts.
            Assert.False(OutboundHttpSecurity.TryValidateUri("http://169.254.169.254/latest/meta-data/", out _));
            Assert.True(OutboundHttpSecurity.IsBlockedAddress(IPAddress.Parse("169.254.169.254"), allowLoopback: true, allowPrivate: true));
            Assert.True(OutboundHttpSecurity.IsBlockedAddress(IPAddress.Parse("fe80::1"), allowLoopback: true, allowPrivate: true));
            Assert.False(OutboundHttpSecurity.IsBlockedAddress(IPAddress.Parse("192.168.1.50"), allowLoopback: false, allowPrivate: true));
            Assert.False(OutboundHttpSecurity.IsBlockedAddress(IPAddress.Parse("100.64.10.5"), allowLoopback: false, allowPrivate: true));

            // BuildCandidates keeps allowlisted LAN/Tailscale stream URLs and drops unlisted/metadata ones.
            var candidates = StreamResolverService.BuildCandidates(Guid.NewGuid(),
            [
                new AIOStream { Name = "LAN Proxy", Url = "http://192.168.1.50:3000/stream/movie.mkv" },
                new AIOStream { Name = "Tailscale Proxy", Url = "https://100.64.10.5:8888/stream/movie2.mkv" },
                new AIOStream { Name = "Metadata SSRF", Url = "http://169.254.169.254/latest/meta-data" },
                new AIOStream { Name = "Unlisted LAN", Url = "http://192.168.1.99/stream/movie3.mkv" }
            ], []);
            Assert.Equal(2, candidates.Count);
        }
        finally
        {
            RestorePlugin(prevPlugin);
        }
    }

    [Fact]
    public async Task PersistenceService_AllowsSymlinkedMountAboveLibraryRootWhileBlockingSymlinksInsideRoot()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "mediarow-symlink-mount-" + Guid.NewGuid().ToString("N"));
        var backingDir = Path.Combine(baseDir, "backing");
        var mountLink = Path.Combine(baseDir, "mount-link");
        var moviesRoot = Path.Combine(mountLink, "movies");
        var outsideDir = Path.Combine(baseDir, "outside");
        Directory.CreateDirectory(Path.Combine(backingDir, "movies"));
        Directory.CreateDirectory(outsideDir);

        try
        {
            try
            {
                Directory.CreateSymbolicLink(mountLink, backingDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Skip symlink creation assertion on unprivileged Windows environments without Developer Mode.
                return;
            }

            // Writing inside moviesRoot (whose ancestor mount-link IS a symlink) must succeed.
            var allowedFolder = Path.Combine(moviesRoot, "Safe Movie (2024) [imdbid-tt1234567]");
            var allowedStrm = Path.Combine(allowedFolder, "Safe Movie (2024).strm");
            PersistenceService.ValidateWriteTarget(moviesRoot, allowedFolder);
            PersistenceService.ValidateWriteTarget(moviesRoot, allowedStrm);

            // A symlink INSIDE moviesRoot must still be rejected.
            var innerLink = Path.Combine(moviesRoot, "Escaped Movie (2024)");
            Directory.CreateSymbolicLink(innerLink, outsideDir);
            Assert.Throws<InvalidOperationException>(() =>
                PersistenceService.ValidateWriteTarget(moviesRoot, Path.Combine(innerLink, "Escaped Movie (2024).strm")));

            // RemoveLockAsync with rootPath stops at moviesRoot and updates the NFO cleanly.
            Directory.CreateDirectory(allowedFolder);
            var nfoPath = Path.Combine(allowedFolder, "movie.nfo");
            await File.WriteAllTextAsync(nfoPath, "<movie><title>Safe</title><lockdata>true</lockdata></movie>");
            await PersistenceService.RemoveLockAsync(nfoPath, moviesRoot);
            Assert.DoesNotContain("lockdata", await File.ReadAllTextAsync(nfoPath));
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task DynamicProvider_ReusesPreflightRelayTicketAndLeavesZeroOrphanTicketsOnClose()
    {
        var prevPlugin = MediarowPlugin.Instance;
        var tempDir = Path.Combine(Path.GetTempPath(), "mediarow-preflight-ticket-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var strmPath = Path.Combine(tempDir, "film.strm");
            await File.WriteAllTextAsync(strmPath, $"{StrmMarker.Scheme}movie/tt1234567");
            InstallPluginConfig(new PluginConfiguration
            {
                Enabled = true,
                StreamProvider = StreamProvider.AIOStreams,
                AIOStreamsUrl = "https://addon.test/x",
                EnableStreamRecovery = true
            });

            var movie = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Ticket Hygiene Film",
                Path = strmPath,
                ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1234567" }
            };
            var library = AioStreamsPlaybackTests.Proxy<ILibraryManager>.Create((method, _) => method.Name switch
            {
                "GetItemById" => movie,
                "UpdateItemAsync" => Task.CompletedTask,
                _ => null
            });

            var probeCalls = 0;
            var encoder = AioStreamsPlaybackTests.Proxy<IMediaEncoder>.Create((method, _) =>
            {
                if (method.Name != "GetMediaInfo") throw new NotSupportedException(method.Name);
                Interlocked.Increment(ref probeCalls);
                return Task.FromResult(new MediaInfo
                {
                    Container = "mkv",
                    MediaStreams =
                    [
                        new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264" },
                        new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "eng", IsDefault = true }
                    ]
                });
            });

            var httpContext = new DefaultHttpContext();
            var accessor = AioStreamsPlaybackTests.Proxy<IHttpContextAccessor>.Create((method, _) =>
                method.Name == "get_HttpContext" ? httpContext : null);
            var host = AioStreamsPlaybackTests.Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");

            using var memory = new MemoryCache(new MemoryCacheOptions());
            var cache = new DynamicItemCache(memory, NullLogger<DynamicItemCache>.Instance);
            var relay = new AioStreamsHttpRelay(memory, host);
            var client = new StubAddonClient();
            var resolver = new StreamResolverService(client, null, NullLogger<StreamResolverService>.Instance);
            var provider = new DynamicAioStreamsMediaSourceProvider(
                client, library, encoder, memory, NullLogger<DynamicAioStreamsMediaSourceProvider>.Instance, cache, relay, accessor, resolver);

            var listed = (await provider.GetMediaSources(movie, CancellationToken.None)).ToArray();
            var selected = Assert.Single(listed);
            httpContext.Features.Set(new DynamicAioStreamsMediaSourceProvider.PlaybackSources(movie.Id, listed));

            // 1. LanguagePreferenceFilter preflight registers 1 relay ticket and probes once.
            var streams = await provider.GetProbedStreamsAsync(selected, CancellationToken.None);
            Assert.Equal(2, streams.Count);
            Assert.Single(memory.Keys.OfType<string>(), key => key.StartsWith("aio-relay:", StringComparison.Ordinal));
            var preflightRelayUrl = selected.Path;

            // 2. OpenMediaSource reuses the exact same preflight relay ticket (still 1 ticket total, 1 probe total).
            using var opened = await provider.OpenMediaSource(selected.OpenToken, [], CancellationToken.None);
            Assert.Equal(1, probeCalls);
            Assert.Equal(preflightRelayUrl, opened.MediaSource.Path);
            Assert.Single(memory.Keys.OfType<string>(), key => key.StartsWith("aio-relay:", StringComparison.Ordinal));

            // 3. Closing the opened live stream leaves ZERO relay tickets in IMemoryCache.
            await opened.Close();
            Assert.DoesNotContain(memory.Keys.OfType<string>(), key => key.StartsWith("aio-relay:", StringComparison.Ordinal));
        }
        finally
        {
            RestorePlugin(prevPlugin);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void InstallPluginConfig(PluginConfiguration config)
    {
        var plugin = (MediarowPlugin)RuntimeHelpers.GetUninitializedObject(typeof(MediarowPlugin));
        typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>)
            .GetProperty("Configuration")!
            .SetValue(plugin, config);
        typeof(MediarowPlugin)
            .GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, plugin);
    }

    private static void RestorePlugin(MediarowPlugin? previous)
    {
        typeof(MediarowPlugin)
            .GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, previous);
    }

    private sealed class StubAddonClient : IAIOStreamsClient
    {
        public bool IsConfigured => true;

        public Task<AIOStreamsResponse?> GetMovieStreamsAsync(string imdbId, CancellationToken cancellationToken = default)
            => Task.FromResult<AIOStreamsResponse?>(new AIOStreamsResponse
            {
                Streams =
                [
                    new AIOStream
                    {
                        Name = "[CDN] 1080p",
                        Url = "https://cdn.example.com/movie.mkv",
                        BehaviorHints = new AIOBehaviorHints { Filename = "movie.mkv", VideoSize = 1000 }
                    }
                ]
            });

        public Task<AIOStreamsResponse?> GetEpisodeStreamsAsync(string imdbId, int season, int episode, CancellationToken cancellationToken = default)
            => GetMovieStreamsAsync(imdbId, cancellationToken);

        public void InvalidateStreams(string imdbId, int? season = null, int? episode = null) { }
    }
}
