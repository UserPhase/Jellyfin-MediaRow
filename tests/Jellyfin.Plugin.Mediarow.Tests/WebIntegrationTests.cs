using System.Text;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.Web;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mediarow.Tests;

[CollectionDefinition("WebIntegration", DisableParallelization = true)]
public sealed class WebIntegrationCollection { }

[Collection("WebIntegration")]
public sealed class WebIntegrationTests
{
    [Theory]
    [InlineData("/", "", "")]
    [InlineData("/web/", "", "")]
    [InlineData("/web/index.html", "", "")]
    [InlineData("/jellyfin/web/", "", "/jellyfin")]
    [InlineData("/jellyfin/web/index.html", "", "/jellyfin")]
    [InlineData("/web/index.html", "/jellyfin", "/jellyfin")]
    [InlineData("/index.html", "/jellyfin", "/jellyfin")]
    public async Task WebIndex_InjectsAssetsUnderServerBasePath(string path, string pathBase, string expectedBase)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var builder = new ApplicationBuilder(services);
        new MediarowWebIntegrationStartupFilter().Configure(app =>
        {
            app.Run(context => context.Response.WriteAsync("<html><head></head><body>Home</body></html>"));
        })(builder);

        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Request.PathBase = pathBase;
        using var output = new MemoryStream();
        context.Response.Body = output;

        await builder.Build()(context);

        string html = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains($"href=\"{expectedBase}/Mediarow/Home/mediarow-home.css?", html);
        Assert.Contains($"src=\"{expectedBase}/Mediarow/Home/mediarow-home.js?", html);
        Assert.Contains("mediarow-web=1", context.Response.Headers.SetCookie.ToString());
    }

    [Theory]
    [InlineData("//evil.example/web/index.html", "")]
    [InlineData("/a/../web/index.html", "")]
    [InlineData("/api-docs/index.html", "")]
    [InlineData("/swagger/index.html", "")]
    public async Task WebIndex_RejectsProtocolRelativeTraversalAndArbitraryIndexPaths(string path, string pathBase)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var builder = new ApplicationBuilder(services);
        new MediarowWebIntegrationStartupFilter().Configure(app =>
        {
            app.Run(context => context.Response.WriteAsync("<html><head></head><body>Other</body></html>"));
        })(builder);

        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Request.PathBase = pathBase;
        using var output = new MemoryStream();
        context.Response.Body = output;

        await builder.Build()(context);

        string html = Encoding.UTF8.GetString(output.ToArray());
        Assert.Equal("<html><head></head><body>Other</body></html>", html);
        Assert.DoesNotContain("mediarow-home.js", html);
    }

    [Fact]
    public async Task WebIndex_SetsSecureScopedCookieStripsValidatorsUsesDeterministicVersionAndPreservesDeflate()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        bool sawConditionalHeader = false;
        var builder = new ApplicationBuilder(services);
        new MediarowWebIntegrationStartupFilter().Configure(app =>
        {
            app.Run(context =>
            {
                sawConditionalHeader = context.Request.Headers.ContainsKey("If-None-Match") ||
                                       context.Request.Headers.ContainsKey("If-Modified-Since");
                context.Response.Headers.ETag = "\"raw-etag\"";
                context.Response.Headers.LastModified = "Wed, 21 Oct 2015 07:28:00 GMT";
                context.Response.ContentType = "text/html; charset=utf-8";
                return context.Response.WriteAsync("<html><head></head><body>Home</body></html>");
            });
        })(builder);
        var pipeline = builder.Build();

        async Task<(string Html, HttpContext Context)> RunAsync()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "GET";
            ctx.Request.Scheme = "https";
            ctx.Request.Path = "/jellyfin/web/index.html";
            ctx.Request.Headers.IfNoneMatch = "\"raw-etag\"";
            ctx.Request.Headers.IfModifiedSince = "Wed, 21 Oct 2015 07:28:00 GMT";
            using var output = new MemoryStream();
            ctx.Response.Body = output;
            await pipeline(ctx);
            return (Encoding.UTF8.GetString(output.ToArray()), ctx);
        }

        var (html1, ctx1) = await RunAsync();
        var (html2, _) = await RunAsync();

        Assert.False(sawConditionalHeader);
        Assert.Equal(html1, html2);
        Assert.False(ctx1.Response.Headers.ContainsKey("ETag"));
        Assert.False(ctx1.Response.Headers.ContainsKey("Last-Modified"));
        string setCookie = ctx1.Response.Headers.SetCookie.ToString();
        Assert.Contains("mediarow-web=1", setCookie);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/jellyfin", setCookie, StringComparison.OrdinalIgnoreCase);

        // Unsupported Content-Encoding (e.g. deflate) passes raw bytes through untouched.
        byte[] rawDeflate = [0x78, 0x9c, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01];
        var deflateBuilder = new ApplicationBuilder(services);
        new MediarowWebIntegrationStartupFilter().Configure(app =>
        {
            app.Run(context =>
            {
                context.Response.ContentType = "text/html";
                context.Response.Headers.ContentEncoding = "deflate";
                return context.Response.Body.WriteAsync(rawDeflate).AsTask();
            });
        })(deflateBuilder);
        var deflateCtx = new DefaultHttpContext();
        deflateCtx.Request.Method = "GET";
        deflateCtx.Request.Path = "/web/index.html";
        using var deflateOut = new MemoryStream();
        deflateCtx.Response.Body = deflateOut;
        await deflateBuilder.Build()(deflateCtx);
        Assert.Equal(rawDeflate, deflateOut.ToArray());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WebIndex_ExpiresStaleWebClientCookieWhenPluginOrHomeRowsDisabled(bool enabled, bool enableHomeRows)
    {
        var original = MediarowPlugin.Instance;
        var tempRoot = Path.Combine(Path.GetTempPath(), "mediarow-web-cookie-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var config = new PluginConfiguration { Enabled = enabled, EnableHomeRows = enableHomeRows };
            var paths = AioStreamsPlaybackTests.Proxy<IApplicationPaths>.Create((_, _) => tempRoot);
            var serializer = AioStreamsPlaybackTests.Proxy<IXmlSerializer>.Create((_, _) => null);
            new TestPlugin(paths, serializer, config).SetConfig();

            using var services = new ServiceCollection().BuildServiceProvider();
            var builder = new ApplicationBuilder(services);
            new MediarowWebIntegrationStartupFilter().Configure(app =>
            {
                app.Run(context => context.Response.WriteAsync("<html><head></head><body>Home</body></html>"));
            })(builder);

            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = "/web/index.html";
            context.Request.Headers.Cookie = $"{AppLibraryFilter.WebClientCookie}=1";
            using var output = new MemoryStream();
            context.Response.Body = output;

            await builder.Build()(context);

            string setCookie = context.Response.Headers.SetCookie.ToString();
            Assert.Contains("mediarow-web=;", setCookie);
            Assert.Contains("expires=Thu, 01 Jan 1970", setCookie);
            Assert.DoesNotContain("mediarow-web=1", setCookie);
        }
        finally
        {
            typeof(MediarowPlugin).GetProperty(nameof(MediarowPlugin.Instance))!.SetValue(null, original);
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private sealed class TestPlugin(IApplicationPaths paths, IXmlSerializer serializer, PluginConfiguration config)
        : MediarowPlugin(paths, serializer, NullLogger<MediarowPlugin>.Instance)
    {
        public void SetConfig() => Configuration = config;
    }
}
