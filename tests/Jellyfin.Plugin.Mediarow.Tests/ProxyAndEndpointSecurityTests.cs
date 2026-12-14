using System.Net;
using System.Net.Http.Headers;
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
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

[CollectionDefinition("ProxyAndEndpointSecurity", DisableParallelization = true)]
public sealed class ProxyAndEndpointSecurityCollection { }

[Collection("ProxyAndEndpointSecurity")]
public sealed class ProxyAndEndpointSecurityTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8096/System/Info")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://10.0.0.1/admin")]
    [InlineData("http://172.16.0.1/internal")]
    [InlineData("http://192.168.1.1/router")]
    [InlineData("http://100.64.0.1/cgnat")]
    [InlineData("http://[::1]:8096/")]
    [InlineData("http://[::ffff:127.0.0.1]:8096/")]
    [InlineData("http://[::ffff:169.254.169.254]/latest/meta-data/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://[fc00::1]/")]
    [InlineData("http://[64:ff9b::169.254.169.254]/")]
    [InlineData("http://localhost:8096/")]
    [InlineData("http://api.localhost/")]
    [InlineData("https://user:secret@public.test/video.mkv")]
    [InlineData("file:///etc/passwd")]
    public void OutboundUrlGuard_RejectsPrivateLoopbackLinkLocalAndUnsafeUrls(string url)
    {
        Assert.False(OutboundHttpSecurity.TryValidateUri(url, out _, allowLoopbackOverride: false));
        var candidates = StreamResolverService.BuildCandidates(Guid.NewGuid(), [new AIOStream { Name = "Bad", Url = url }], []);
        Assert.Empty(candidates);
    }

    [Fact]
    public void OutboundUrlGuard_AllowsPublicUrlsAndExplicitLoopbackOptIn()
    {
        Assert.True(OutboundHttpSecurity.TryValidateUri("https://93.184.216.34/video.mkv", out _, allowLoopbackOverride: false));
        Assert.False(OutboundHttpSecurity.TryValidateUri("http://127.0.0.1:18766/media.mp4", out _, allowLoopbackOverride: false));
        Assert.True(OutboundHttpSecurity.TryValidateUri("http://127.0.0.1:18766/media.mp4", out _, allowLoopbackOverride: true));
    }

    [Theory]
    [InlineData("Host", "internal.local")]
    [InlineData("Connection", "keep-alive")]
    [InlineData("Keep-Alive", "timeout=5")]
    [InlineData("Transfer-Encoding", "chunked")]
    [InlineData("TE", "trailers")]
    [InlineData("Trailer", "Expires")]
    [InlineData("Upgrade", "websocket")]
    [InlineData("Content-Length", "10")]
    [InlineData("Proxy-Authorization", "Basic secret")]
    [InlineData("X-Forwarded-For", "127.0.0.1")]
    [InlineData("X-Forwarded-Host", "internal.local")]
    [InlineData("Forwarded", "for=127.0.0.1")]
    [InlineData("X-Real-IP", "127.0.0.1")]
    public void StreamResolver_StripsForbiddenHopByHopProxyHeadersWhileKeepingSafeHeaders(string name, string value)
    {
        var stream = new AIOStream
        {
            Name = "Header Test",
            Url = "https://cdn.example.com/movie.mkv",
            BehaviorHints = new AIOBehaviorHints
            {
                ProxyHeaders = new AIOProxyHeaders
                {
                    Request = new Dictionary<string, string>
                    {
                        [name] = value,
                        ["Referer"] = "https://good.example.com/"
                    }
                }
            }
        };
        var candidates = StreamResolverService.BuildCandidates(Guid.NewGuid(), [stream], []);
        var candidate = Assert.Single(candidates);
        Assert.False(candidate.Headers.ContainsKey(name));
        Assert.Equal("https://good.example.com/", candidate.Headers["Referer"]);
    }

    [Theory]
    [InlineData("Referer", "https://good.test\r\nX-Injected: yes")]
    [InlineData("Bad Header", "value")]
    public void StreamResolver_RejectsSyntacticallyInvalidOrCrlfInjectedProxyHeaders(string name, string value)
    {
        var stream = new AIOStream
        {
            Name = "Injected Header Test",
            Url = "https://cdn.example.com/movie.mkv",
            BehaviorHints = new AIOBehaviorHints
            {
                ProxyHeaders = new AIOProxyHeaders
                {
                    Request = new Dictionary<string, string> { [name] = value }
                }
            }
        };
        Assert.Empty(StreamResolverService.BuildCandidates(Guid.NewGuid(), [stream], []));
    }

    [Fact]
    public void RelayRewriteManifest_ScopesHeadersToOriginRejectsUserInfoSsrfAndExcessiveEntries()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var relay = new AioStreamsHttpRelay(memory, Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096"));
        var origin = new Uri("https://cdn.example.com/hls/master.m3u8");
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer origin-secret", ["Referer"] = "https://cdn.example.com" };

        var rewritten = relay.RewriteManifest("#EXTM3U\nseg1.ts\nhttps://other.example.net/seg2.ts\n", origin, headers);
        var tickets = System.Text.RegularExpressions.Regex.Matches(rewritten, @"Source/([a-f0-9]+)")
            .Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(2, tickets.Length);
        Assert.Equal("Bearer origin-secret", relay.Get(tickets[0])!.Headers["Authorization"]);
        Assert.Empty(relay.Get(tickets[1])!.Headers);

        Assert.Throws<InvalidOperationException>(() =>
            relay.RewriteManifest("#EXTM3U\nhttps://user:pass@cdn.example.com/seg.ts\n", origin, headers));
        Assert.Throws<InvalidOperationException>(() =>
            relay.RewriteManifest("#EXTM3U\nhttp://169.254.169.254/latest/meta-data/\n", origin, headers));

        var huge = "#EXTM3U\n" + string.Join("\n", Enumerable.Range(0, OutboundHttpSecurity.MaxManifestEntries + 1).Select(i => $"seg{i}.ts"));
        Assert.Throws<InvalidOperationException>(() => relay.RewriteManifest(huge, origin, headers));

        relay.Revoke(tickets[0]);
        Assert.Null(relay.Get(tickets[0]));
    }

    [Theory]
    [InlineData("X-Forwarded-For", "198.51.100.10")]
    [InlineData("X-Forwarded-Host", "jellyfin.example.com")]
    [InlineData("X-Real-IP", "198.51.100.10")]
    [InlineData("Forwarded", "for=198.51.100.10")]
    public async Task RelayController_RejectsLoopbackRequestsWithReverseProxyHeaders(string headerName, string headerValue)
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var relay = new AioStreamsHttpRelay(memory, Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096"));
        var ticket = relay.Register("https://cdn.example.com/file.mkv", new Dictionary<string, string>()).Split('/').Last();
        var handler = new StubHandler((_, _) => throw new Exception("Should not contact upstream."));
        var http = new DefaultHttpContext { Connection = { RemoteIpAddress = IPAddress.Loopback } };
        http.Request.Method = "GET";
        http.Request.Host = new HostString("127.0.0.1", 8096);
        http.Request.Headers[headerName] = headerValue;
        var controller = new AioStreamsSourceController(relay, new ClientFactory(handler), NullLogger<AioStreamsSourceController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        Assert.IsType<NotFoundResult>(await controller.GetSource(ticket, default));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task RelayController_RejectsNonLoopbackHostBlocksSsrfRedirectAndStripsCrossOriginHeaders()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var relay = new AioStreamsHttpRelay(memory, Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096"));
        var ticket = relay.Register("https://origin.example.com/video.mkv", new Dictionary<string, string> { ["Authorization"] = "Bearer secret" }).Split('/').Last();

        // 1. Non-loopback Host header rejected even from loopback IP
        var badHostHttp = new DefaultHttpContext { Connection = { RemoteIpAddress = IPAddress.Loopback } };
        badHostHttp.Request.Method = "GET";
        badHostHttp.Request.Host = new HostString("public.example.com");
        var noopHandler = new StubHandler((_, _) => throw new Exception("Should not contact upstream."));
        var badHostController = new AioStreamsSourceController(relay, new ClientFactory(noopHandler), NullLogger<AioStreamsSourceController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = badHostHttp }
        };
        Assert.IsType<NotFoundResult>(await badHostController.GetSource(ticket, default));

        // 2. 302 redirect to metadata IP is blocked
        var ssrfHandler = new StubHandler((req, _) =>
        {
            Assert.Equal("origin.example.com", req.RequestUri!.DnsSafeHost);
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data/");
            return Task.FromResult(redirect);
        });
        var ssrfHttp = new DefaultHttpContext { Connection = { RemoteIpAddress = IPAddress.Loopback } };
        ssrfHttp.Request.Method = "GET";
        ssrfHttp.Request.Host = new HostString("127.0.0.1", 8096);
        var ssrfController = new AioStreamsSourceController(relay, new ClientFactory(ssrfHandler), NullLogger<AioStreamsSourceController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = ssrfHttp }
        };
        var ssrfResult = Assert.IsType<StatusCodeResult>(await ssrfController.GetSource(ticket, default));
        Assert.Equal(502, ssrfResult.StatusCode);

        // 3. Cross-origin 302 redirect to another public host strips Authorization
        bool sawSecondHop = false;
        var crossOriginHandler = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.DnsSafeHost == "origin.example.com")
            {
                Assert.True(req.Headers.Contains("Authorization"));
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://cdn2.example.net/video.mkv");
                return Task.FromResult(redirect);
            }

            sawSecondHop = true;
            Assert.False(req.Headers.Contains("Authorization"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        });
        var crossHttp = new DefaultHttpContext { Connection = { RemoteIpAddress = IPAddress.Loopback } };
        crossHttp.Request.Method = "GET";
        crossHttp.Request.Host = new HostString("127.0.0.1", 8096);
        crossHttp.Response.Body = new MemoryStream();
        var crossController = new AioStreamsSourceController(relay, new ClientFactory(crossOriginHandler), NullLogger<AioStreamsSourceController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = crossHttp }
        };
        Assert.IsType<EmptyResult>(await crossController.GetSource(ticket, default));
        Assert.True(sawSecondHop);
    }

    [Fact]
    public async Task RelayController_RejectsOversizedManifest()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var relay = new AioStreamsHttpRelay(memory, Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096"));
        var ticket = relay.Register("https://cdn.example.com/master.m3u8", new Dictionary<string, string>(), isManifest: true).Split('/').Last();
        var oversized = new byte[OutboundHttpSecurity.MaxManifestBytes + 1024];
        Array.Fill(oversized, (byte)'A');
        var handler = new StubHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(oversized) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.apple.mpegurl");
            return Task.FromResult(response);
        });
        var http = new DefaultHttpContext { Connection = { RemoteIpAddress = IPAddress.Loopback } };
        http.Request.Method = "GET";
        var controller = new AioStreamsSourceController(relay, new ClientFactory(handler), NullLogger<AioStreamsSourceController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var result = Assert.IsType<StatusCodeResult>(await controller.GetSource(ticket, default));
        Assert.Equal(502, result.StatusCode);
    }

    [Fact]
    public void MediarowController_ImageAndSubtitleEndpointsRequireAuthorizeAttribute()
    {
        Assert.NotNull(typeof(MediarowController).GetMethod(nameof(MediarowController.GetItemImage))!.GetCustomAttribute<AuthorizeAttribute>());
        Assert.NotNull(typeof(MediarowController).GetMethod(nameof(MediarowController.GetSubtitleVtt))!.GetCustomAttribute<AuthorizeAttribute>());
        Assert.NotNull(typeof(MediarowController).GetMethod(nameof(MediarowController.GetSubtitleJs))!.GetCustomAttribute<AuthorizeAttribute>());
    }

    [Theory]
    [InlineData("image/svg+xml")]
    [InlineData("text/html")]
    [InlineData("application/javascript")]
    public async Task ImageProxies_RejectSvgAndHtmlContentTypesAndAllowRasterImagesWithSecurityHeaders(string unsafeType)
    {
        using var f = new Fixture();
        var item = f.Movie("PG");
        f.Cache.StoreItem(item, "https://images.example.com/poster.img");
        var unsafeHandler = new StubHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<svg onload=alert(1)></svg>") };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue(unsafeType);
            return Task.FromResult(resp);
        });

        var controller = f.Controller(new ClientFactory(unsafeHandler));
        Assert.IsType<NotFoundResult>(await controller.GetItemImage(item.Id, default));

        var filter = new ImageFilter(f.Cache, new ClientFactory(unsafeHandler), NullLogger<ImageFilter>.Instance, f.Guard());
        var filterCtx = f.FilterContext("Image", "GetItemImage", new() { ["itemId"] = item.Id });
        await filter.OnActionExecutionAsync(filterCtx, () => throw new Exception("Should not fall through after rejecting unsafe content type."));
        Assert.IsType<NotFoundResult>(filterCtx.Result);

        var safeHandler = new StubHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]) };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(resp);
        });
        var okController = f.Controller(new ClientFactory(safeHandler));
        var okResult = Assert.IsType<FileContentResult>(await okController.GetItemImage(item.Id, default));
        Assert.Equal("image/png", okResult.ContentType);
        Assert.Equal("nosniff", okController.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("default-src 'none'; sandbox", okController.Response.Headers["Content-Security-Policy"].ToString());
    }

    [Fact]
    public async Task MediarowController_EnforcesAuthAndParentalVisibilityOnImagesAndSubtitles()
    {
        using var f = new Fixture();
        var restricted = f.Movie("R");
        f.Cache.StoreItem(restricted, "https://images.example.com/r.jpg");
        var handler = new StubHandler((_, _) => throw new Exception("Denied request must never fetch upstream."));

        // Unauthenticated
        var anonController = f.Controller(new ClientFactory(handler), authenticated: false);
        Assert.IsType<UnauthorizedResult>(await anonController.GetItemImage(restricted.Id, default));
        Assert.IsType<UnauthorizedResult>(await anonController.GetSubtitleVtt(restricted.Id, "en", default));
        Assert.IsType<UnauthorizedResult>(await anonController.GetSubtitleJs(restricted.Id, "en", default));

        // Authenticated restricted user (MaxParentalRatingScore = 13 < R = 17)
        var userController = f.Controller(new ClientFactory(handler), authenticated: true);
        Assert.IsType<NotFoundResult>(await userController.GetItemImage(restricted.Id, default));
        Assert.IsType<NotFoundResult>(await userController.GetSubtitleVtt(restricted.Id, "en", default));
        Assert.IsType<NotFoundResult>(await userController.GetSubtitleJs(restricted.Id, "en", default));
    }

    [Fact]
    public async Task SubtitleServiceAndFilter_UseAppCachePathRejectOversizedFilesAndNegativeIndex()
    {
        using var f = new Fixture();
        f.Config.SubtitleCachePath = "/tmp/jellyfin-mediarow-subtitles";
        var service = new SubtitleService(null!, f.Cache, NullLogger<SubtitleService>.Instance, f.Paths);
        var resolvedCachePath = service.GetSubtitleCachePath();
        Assert.StartsWith(Path.GetFullPath(f.Root), resolvedCachePath, StringComparison.OrdinalIgnoreCase);

        var item = f.Movie("PG");
        f.Cache.StoreItem(item);
        var oversizedPath = Path.Combine(resolvedCachePath, $"{item.Id}_en.vtt");
        await using (var fs = File.Create(oversizedPath))
        {
            fs.SetLength(SubtitleService.MaxSubtitleFileBytes + 1);
        }
        Assert.Null(await service.GetSubtitleContentAsync(item.Id, "en"));
        Assert.Null(await service.GetSubtitleContentAsync(item.Id, "../../etc/passwd"));

        f.Cache.StoreSubtitles(item.Id, [new CachedSubtitle { Language = "English", LanguageCode = "en", FilePath = oversizedPath }]);
        var filter = new SubtitleFilter(f.Cache, service, NullLogger<SubtitleFilter>.Instance, f.Guard());
        var negCtx = f.FilterContext("Subtitle", "GetSubtitle", new() { ["routeItemId"] = item.Id, ["routeIndex"] = -1 });
        await filter.OnActionExecutionAsync(negCtx, () => throw new Exception("Negative index should return 404."));
        Assert.IsType<NotFoundResult>(negCtx.Result);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return send(request, cancellationToken);
        }
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class TestPlugin(IApplicationPaths paths, IXmlSerializer serializer, PluginConfiguration config)
        : MediarowPlugin(paths, serializer, NullLogger<MediarowPlugin>.Instance)
    {
        public void SetConfig() => Configuration = config;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly MediarowPlugin? _original = MediarowPlugin.Instance;
        public readonly string Root = Path.Combine(Path.GetTempPath(), "mediarow-sec-" + Guid.NewGuid().ToString("N"));
        public readonly MemoryCache Memory = new(new MemoryCacheOptions());
        public readonly BoundedImageCache ImageCache = new();
        public readonly User User = new("caller", "test", "test") { Id = Guid.NewGuid(), MaxParentalRatingScore = 13 };
        public readonly PluginConfiguration Config = new() { Enabled = true };
        public readonly IApplicationPaths Paths;
        public readonly IUserManager Users;
        public readonly DynamicItemCache Cache;
        public ClaimsPrincipal Principal => new(new ClaimsIdentity([new Claim(UserPermissionGuard.UserIdClaim, User.Id.ToString())], "test"));

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Paths = Proxy<IApplicationPaths>.Create((_, _) => Root);
            new TestPlugin(Paths, Proxy<IXmlSerializer>.Create((_, _) => null), Config).SetConfig();
            User.SetPermission(PermissionKind.EnableAllFolders, true);
            Users = Proxy<IUserManager>.Create((_, _) => User);
            Cache = new(Memory, NullLogger<DynamicItemCache>.Instance);
        }

        public BaseItemDto Movie(string rating) => new()
        {
            Id = Guid.NewGuid(),
            Type = BaseItemKind.Movie,
            Name = "Movie",
            OfficialRating = rating,
            ProviderIds = new() { ["Mediarow"] = "movie:tt1234567", ["Imdb"] = "tt1234567" }
        };

        public UserPermissionGuard Guard()
        {
            var library = Proxy<ILibraryManager>.Create((_, _) => null);
            var loc = Proxy<ILocalizationManager>.Create((_, args) =>
                string.Equals(args?[0]?.ToString(), "R", StringComparison.OrdinalIgnoreCase)
                    ? new ParentalRatingScore(17, null)
                    : new ParentalRatingScore(10, null));
            return new UserPermissionGuard(Users, library, loc, Cache, Memory);
        }

        public MediarowController Controller(IHttpClientFactory factory, bool authenticated = true)
        {
            var subtitles = new SubtitleService(null!, Cache, NullLogger<SubtitleService>.Instance, Paths);
            var http = new DefaultHttpContext();
            if (authenticated) http.User = Principal;
            return new MediarowController(Cache, subtitles, null!, factory, NullLogger<MediarowController>.Instance, null!, Memory, Guard(), imageCache: ImageCache)
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };
        }

        public ActionExecutingContext FilterContext(string controller, string action, Dictionary<string, object?> args) => new(
            new ActionContext(new DefaultHttpContext { User = Principal }, new RouteData(),
                new ControllerActionDescriptor { ControllerName = controller, ActionName = action }),
            [], args, new object());

        public void Dispose()
        {
            typeof(MediarowPlugin).GetProperty(nameof(MediarowPlugin.Instance))!.SetValue(null, _original);
            Memory.Dispose();
            ImageCache.Dispose();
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
