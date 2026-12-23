using System.Security.Cryptography;
using System.Text;
using System.IO.Compression;
using System.Net;
using Jellyfin.Plugin.Mediarow.Filters;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Mediarow.Web;

/// <summary>
/// Injects Mediarow's own Home row assets into Jellyfin Web.
/// </summary>
public sealed class MediarowWebIntegrationStartupFilter : IStartupFilter
{
    private static readonly string AssetVersion = BuildAssetVersion();

    private static string BuildAssetVersion()
    {
        var assembly = typeof(MediarowWebIntegrationStartupFilter).Assembly;
        var version = assembly.GetName().Version?.ToString() ?? "1";
        using var sha = SHA256.Create();
        foreach (string resource in new[] { "Jellyfin.Plugin.Mediarow.Web.mediarow-home.js", "Jellyfin.Plugin.Mediarow.Web.mediarow-home.css", "Jellyfin.Plugin.Mediarow.Web.mediarow-player.css" })
        {
            using Stream? stream = assembly.GetManifestResourceStream(resource);
            if (stream == null)
            {
                continue;
            }

            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            byte[] bytes = buffer.ToArray();
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        string hash = Convert.ToHexString(sha.Hash ?? Array.Empty<byte>()).ToLowerInvariant();
        return hash.Length >= 8 ? $"{version}-{hash[..8]}" : version;
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return applicationBuilder =>
        {
            applicationBuilder.Use(async (context, nextMiddleware) =>
            {
                if (!IsWebIndexRequest(context.Request) || !TryGetSafeWebBasePath(context.Request, out string webBasePath))
                {
                    await nextMiddleware();
                    return;
                }

                var config = MediarowPlugin.Instance?.Configuration;
                bool pluginActive = config?.Enabled != false;
                bool homeRowsActive = pluginActive && config?.EnableHomeRows != false;

                if (!pluginActive)
                {
                    ExpireWebClientCookieIfPresent(context, webBasePath);
                    await nextMiddleware();
                    return;
                }

                // Prevent static-file middleware from returning 304 Not Modified without injected assets.
                context.Request.Headers.Remove("If-None-Match");
                context.Request.Headers.Remove("If-Modified-Since");

                Stream originalBody = context.Response.Body;
                await using var buffer = new MemoryStream();
                context.Response.Body = buffer;
                try
                {
                    await nextMiddleware();
                    buffer.Position = 0;
                    string? contentEncoding = context.Response.Headers.ContentEncoding;
                    bool isHtml = context.Response.StatusCode == StatusCodes.Status200OK &&
                        (string.IsNullOrEmpty(context.Response.ContentType) ||
                         context.Response.ContentType.Contains("text/html", StringComparison.OrdinalIgnoreCase));
                    if (!isHtml || !IsSupportedContentEncoding(contentEncoding))
                    {
                        context.Response.Body = originalBody;
                        await buffer.CopyToAsync(context.Response.Body, context.RequestAborted);
                        return;
                    }

                    string html = await ReadResponseTextAsync(buffer, contentEncoding);
                    string updatedHtml = InjectAssets(html, webBasePath);
                    context.Response.Body = originalBody;
                    byte[] responseBytes = EncodeResponseText(updatedHtml, contentEncoding);
                    context.Response.Headers.Remove("ETag");
                    context.Response.Headers.Remove("Last-Modified");
                    context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                    context.Response.Headers.Pragma = "no-cache";
                    context.Response.ContentLength = responseBytes.Length;
                    if (homeRowsActive && updatedHtml.Contains("mediarow-home.js", StringComparison.OrdinalIgnoreCase))
                    {
                        // Marks clients running the injected rows so they do not also get the app libraries.
                        context.Response.Cookies.Append(AppLibraryFilter.WebClientCookie, "1", BuildCookieOptions(context, webBasePath, TimeSpan.FromDays(7)));
                    }
                    else
                    {
                        ExpireWebClientCookieIfPresent(context, webBasePath);
                    }

                    await context.Response.Body.WriteAsync(responseBytes, context.RequestAborted);
                }
                finally
                {
                    context.Response.Body = originalBody;
                }
            });

            next(applicationBuilder);
        };
    }

    private static CookieOptions BuildCookieOptions(HttpContext context, string webBasePath, TimeSpan? maxAge = null)
    {
        return new CookieOptions
        {
            Path = string.IsNullOrEmpty(webBasePath) ? "/" : webBasePath,
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            IsEssential = true,
            SameSite = SameSiteMode.Lax,
            MaxAge = maxAge
        };
    }

    private static void ExpireWebClientCookieIfPresent(HttpContext context, string webBasePath)
    {
        if (!context.Request.Cookies.ContainsKey(AppLibraryFilter.WebClientCookie))
        {
            return;
        }

        context.Response.Cookies.Delete(AppLibraryFilter.WebClientCookie, BuildCookieOptions(context, webBasePath));
        if (!string.IsNullOrEmpty(webBasePath))
        {
            // Also clear any legacy root-scoped cookie left by older versions.
            context.Response.Cookies.Delete(AppLibraryFilter.WebClientCookie, BuildCookieOptions(context, string.Empty));
        }
    }

    private static bool IsWebIndexRequest(HttpRequest request)
    {
        if (!request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string path = request.Path.Value ?? string.Empty;
        return path == "/" ||
               path.Equals("/index.html", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetSafeWebBasePath(HttpRequest request, out string webBasePath)
    {
        webBasePath = string.Empty;
        // Capture the full path before Jellyfin's BaseUrl mapping temporarily changes PathBase.
        string path = request.PathBase.Add(request.Path).ToUriComponent();
        if (path.StartsWith("//", StringComparison.Ordinal) ||
            path.Contains("..", StringComparison.Ordinal) ||
            path.IndexOfAny(['\\', '\r', '\n', '"', '\'', '<', '>']) >= 0)
        {
            return false;
        }

        string candidate = path;
        foreach (string suffix in new[] { "/web/index.html", "/web/", "/index.html" })
        {
            if (candidate.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                candidate = candidate[..^suffix.Length];
                break;
            }
        }

        candidate = candidate.TrimEnd('/');
        if (candidate.Length == 0)
        {
            webBasePath = string.Empty;
            return true;
        }

        if (!candidate.StartsWith('/') || candidate.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        webBasePath = candidate;
        return true;
    }

    private static bool IsSupportedContentEncoding(string? contentEncoding)
    {
        if (string.IsNullOrWhiteSpace(contentEncoding))
        {
            return true;
        }

        string normalized = contentEncoding.Trim();
        return normalized.Equals("gzip", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("br", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("identity", StringComparison.OrdinalIgnoreCase);
    }

    private static string InjectAssets(string html, string webBasePath)
    {
        const string marker = "</head>";
        if (!html.Contains(marker, StringComparison.OrdinalIgnoreCase) ||
            html.Contains("mediarow-home.js", StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        string assetPath = WebUtility.HtmlEncode(webBasePath + "/Mediarow/Home/");
        string version = WebUtility.UrlEncode(AssetVersion);
        string assets = $"<link rel=\"stylesheet\" href=\"{assetPath}mediarow-home.css?v={version}\" />" +
            $"<script defer src=\"{assetPath}mediarow-home.js?v={version}\"></script>";
        int index = html.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return html.Insert(index, assets);
    }

    private static async Task<string> ReadResponseTextAsync(Stream responseBody, string? contentEncoding)
    {
        Stream source = responseBody;
        if (contentEncoding?.Contains("gzip", StringComparison.OrdinalIgnoreCase) == true)
        {
            source = new GZipStream(responseBody, CompressionMode.Decompress, leaveOpen: true);
        }
        else if (contentEncoding?.Contains("br", StringComparison.OrdinalIgnoreCase) == true)
        {
            source = new BrotliStream(responseBody, CompressionMode.Decompress, leaveOpen: true);
        }

        using (source)
        {
            using var reader = new StreamReader(source, Encoding.UTF8, leaveOpen: true);
            return await reader.ReadToEndAsync();
        }
    }

    private static byte[] EncodeResponseText(string html, string? contentEncoding)
    {
        byte[] text = Encoding.UTF8.GetBytes(html);
        if (string.IsNullOrWhiteSpace(contentEncoding))
        {
            return text;
        }

        using var output = new MemoryStream();
        Stream compressor = contentEncoding.Contains("gzip", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)
            : contentEncoding.Contains("br", StringComparison.OrdinalIgnoreCase)
                ? new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true)
                : output;
        using (compressor)
        {
            compressor.Write(text, 0, text.Length);
        }

        return output.ToArray();
    }
}
