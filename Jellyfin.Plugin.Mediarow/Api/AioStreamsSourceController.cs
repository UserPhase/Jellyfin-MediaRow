using System.Buffers;
using System.Diagnostics;
using System.Net;
using Jellyfin.Plugin.Mediarow.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Api;

[ApiController]
[Route("Mediarow/AIOStreams/Source")]
public sealed class AioStreamsSourceController(
    AioStreamsHttpRelay relay, IHttpClientFactory clientFactory, ILogger<AioStreamsSourceController> logger,
    StreamResolverService? resolver = null) : ControllerBase
{
    private static readonly TimeSpan TransientRetryDelay = TimeSpan.FromMilliseconds(300);
    private const int StreamCopyBufferSize = 64 * 1024;

    internal TimeSpan StreamReadIdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    private static readonly string[] ReverseProxyHeaders =
    [
        "X-Forwarded-For",
        "X-Forwarded-Host",
        "X-Real-IP",
        "Forwarded"
    ];

    [AllowAnonymous]
    [HttpGet("{ticket}")]
    [HttpHead("{ticket}")]
    public async Task<IActionResult> GetSource(string ticket, CancellationToken cancellationToken)
    {
        if (!IsDirectLoopbackRequest() || !Guid.TryParseExact(ticket.Split('.', 2)[0], "N", out _))
        {
            return NotFound();
        }

        var target = relay.Get(ticket);
        if (target == null) return NotFound();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var rawTicket = ticket.Split('.', 2)[0];
        var ticketPrefix = rawTicket.Length > 8 ? rawTicket[..8] : rawTicket;
        var playId = target.PlayId ?? "-";
        var rawRange = Request.Headers.Range.ToString();
        var rangeLog = !string.IsNullOrEmpty(rawRange) && OutboundHttpSecurity.IsHeaderValueSafe(rawRange) ? rawRange : "-";
        using var client = clientFactory.CreateClient(OutboundHttpSecurity.RelayClientName);
        client.Timeout = Timeout.InfiniteTimeSpan;
        try
        {
            HttpResponseMessage upstream;
            Uri effectiveUri;
            var recovered = false;
            var retried = false;
            var forceFullManifest = false;
            var isManifest = target.IsManifest;
            while (true)
            {
                if (!OutboundHttpSecurity.TryValidateUri(target.Url, out var targetUri))
                {
                    logger.LogWarning("[Mediarow] Play {PlayId}: blocked relay target URI for ticket {Ticket}", playId, ticketPrefix);
                    return StatusCode(502);
                }

                try
                {
                    (upstream, effectiveUri) = await OutboundHttpSecurity.SendWithValidatedRedirectsAsync(
                        client,
                        targetUri,
                        (uri, sameOrigin) => BuildRequest(target, uri, sameOrigin, omitRange: forceFullManifest, omitIfRange: recovered),
                        OutboundHttpSecurity.RelayHeaderTimeout,
                        cancellationToken,
                        skipInitialValidation: true).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (!retried && !OutboundHttpSecurity.IsPolicyRejection(ex))
                {
                    retried = true;
                    logger.LogDebug("[Mediarow] Play {PlayId}: relay {Ticket} connection failed; retrying once", playId, ticketPrefix);
                    await Task.Delay(TransientRetryDelay, cancellationToken);
                    continue;
                }

                var status = (int)upstream.StatusCode;
                if (status is 401 or 403 or 404 or 410 && !recovered && target.Recovery != null && resolver != null)
                {
                    // Signed upstream links expire after a limited time; a long pause or seek after expiry gets 403/404.
                    recovered = true;
                    var recoveryStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    var fresh = await TryRecoverAsync(target.Recovery, cancellationToken);
                    var recoveryMs = System.Diagnostics.Stopwatch.GetElapsedTime(recoveryStarted).TotalMilliseconds;
                    if (fresh != null && !fresh.Url.Equals(target.Url, StringComparison.Ordinal))
                    {
                        upstream.Dispose();
                        target = target with { Url = fresh.Url, Headers = fresh.Headers };
                        relay.Replace(ticket, target);
                        logger.LogInformation("[Mediarow] Play {PlayId}: relay {Ticket} returned HTTP {Status}; switched to a freshly resolved link in {RecoveryMs:F2} ms (range={Range})",
                            playId, ticketPrefix, status, recoveryMs, rangeLog);
                        continue;
                    }
                    logger.LogWarning("[Mediarow] Play {PlayId}: relay {Ticket} recovery after HTTP {Status} found no replacement link in {RecoveryMs:F2} ms (range={Range})",
                        playId, ticketPrefix, status, recoveryMs, rangeLog);
                }
                else if (status is 408 or 429 or >= 500 && !retried)
                {
                    retried = true;
                    upstream.Dispose();
                    await Task.Delay(TransientRetryDelay, cancellationToken);
                    continue;
                }

                var contentType = upstream.Content.Headers.ContentType?.MediaType;
                isManifest = target.IsManifest ||
                    contentType is "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "audio/mpegurl";
                if (!HttpMethods.IsHead(Request.Method) &&
                    isManifest &&
                    upstream.StatusCode == HttpStatusCode.PartialContent &&
                    !forceFullManifest)
                {
                    // Ranged requests against extensionless HLS manifest URLs can return a truncated 206 slice;
                    // re-fetch without Range so the rewritten manifest is complete.
                    forceFullManifest = true;
                    upstream.Dispose();
                    continue;
                }

                break;
            }

            using var response = upstream;
            var ttfbMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (!HttpMethods.IsHead(Request.Method) && upstream.IsSuccessStatusCode && isManifest)
            {
                var manifest = await OutboundHttpSecurity.ReadBoundedStringAsync(
                    upstream.Content,
                    OutboundHttpSecurity.MaxManifestBytes,
                    OutboundHttpSecurity.ManifestReadTimeout,
                    cancellationToken);
                var rewritten = relay.RewriteManifest(manifest, effectiveUri, target.Headers, ticket);
                logger.LogDebug("[Mediarow] Play {PlayId}: relay {Ticket} {Method} range={Range} status={Status} ttfb={Ttfb:F2} ms total={Total:F2} ms recovered={Recovered} retried={Retried} manifest=True",
                    playId, ticketPrefix, Request.Method, rangeLog, (int)upstream.StatusCode, ttfbMs,
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, recovered, retried);
                return Content(rewritten, "application/vnd.apple.mpegurl");
            }
            Response.StatusCode = (int)upstream.StatusCode;
            foreach (var name in new[] { "Content-Type", "Content-Length", "Content-Range", "Accept-Ranges", "ETag", "Last-Modified" })
            {
                if (isManifest && name == "Content-Length") continue;
                if (upstream.Content.Headers.TryGetValues(name, out var values) || upstream.Headers.TryGetValues(name, out values))
                {
                    Response.Headers[name] = string.Join(", ", values);
                }
            }

            if (!upstream.IsSuccessStatusCode)
            {
                logger.LogWarning("[Mediarow] Play {PlayId}: relay {Ticket} returned HTTP {Status} (range={Range}, ttfb={Ttfb:F2} ms)",
                    playId, ticketPrefix, (int)upstream.StatusCode, rangeLog, ttfbMs);
            }
            if (!HttpMethods.IsHead(Request.Method))
            {
                await CopyWithIdleTimeoutAsync(upstream.Content, Response.Body, StreamReadIdleTimeout, cancellationToken).ConfigureAwait(false);
            }
            logger.LogDebug("[Mediarow] Play {PlayId}: relay {Ticket} {Method} range={Range} status={Status} ttfb={Ttfb:F2} ms total={Total:F2} ms recovered={Recovered} retried={Retried} manifest={Manifest}",
                playId, ticketPrefix, Request.Method, rangeLog, (int)upstream.StatusCode, ttfbMs,
                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, recovered, retried, isManifest);
            return new EmptyResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IOException) when (cancellationToken.IsCancellationRequested || Response.HasStarted)
        {
            logger.LogDebug("[Mediarow] Relayed stream disconnected by client or transport");
            if (Response.HasStarted)
            {
                HttpContext.Abort();
            }
            return new EmptyResult();
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("[Mediarow] Header-dependent source relay failed");
            if (Response.HasStarted)
            {
                HttpContext.Abort();
                return new EmptyResult();
            }
            return StatusCode(502);
        }
        catch (InvalidOperationException)
        {
            logger.LogWarning("[Mediarow] Header-dependent HLS manifest could not be rewritten");
            return StatusCode(502);
        }
    }

    private static async Task CopyWithIdleTimeoutAsync(
        HttpContent content,
        Stream destination,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(StreamCopyBufferSize);
        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long readStartTicks = 0;
        Timer? watchdog = null;
        if (idleTimeout != Timeout.InfiniteTimeSpan && idleTimeout > TimeSpan.Zero)
        {
            var checkInterval = idleTimeout <= TimeSpan.FromMilliseconds(500)
                ? TimeSpan.FromMilliseconds(Math.Max(15, idleTimeout.TotalMilliseconds / 2))
                : TimeSpan.FromSeconds(Math.Min(5, idleTimeout.TotalSeconds / 4));
            watchdog = new Timer(_ =>
            {
                var started = Volatile.Read(ref readStartTicks);
                if (started != 0 && Stopwatch.GetElapsedTime(started) >= idleTimeout)
                {
                    try
                    {
                        readTimeoutCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }, null, checkInterval, checkInterval);
        }

        try
        {
            while (true)
            {
                var now = Stopwatch.GetTimestamp();
                Volatile.Write(ref readStartTicks, now == 0 ? 1 : now);
                int read;
                try
                {
                    read = await source.ReadAsync(buffer.AsMemory(0, StreamCopyBufferSize), readTimeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && readTimeoutCts.IsCancellationRequested)
                {
                    throw new HttpRequestException("Upstream relay stream stalled while reading body.", null, HttpStatusCode.GatewayTimeout);
                }
                finally
                {
                    Volatile.Write(ref readStartTicks, 0);
                }

                if (read == 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            watchdog?.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool IsDirectLoopbackRequest()
    {
        var address = HttpContext.Connection.RemoteIpAddress;
        if (address == null || !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
        {
            return false;
        }

        // FFmpeg and Jellyfin probe requests on loopback never carry reverse-proxy forwarding headers.
        foreach (var header in ReverseProxyHeaders)
        {
            if (Request.Headers.ContainsKey(header))
            {
                return false;
            }
        }

        if (Request.Host.HasValue)
        {
            var host = Request.Host.Host;
            if (!string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) &&
                (!IPAddress.TryParse(host, out var hostIp) ||
                 !IPAddress.IsLoopback(hostIp.IsIPv4MappedToIPv6 ? hostIp.MapToIPv4() : hostIp)))
            {
                return false;
            }
        }

        return true;
    }

    private HttpRequestMessage BuildRequest(
        AioStreamsHttpRelay.RelayTarget target,
        Uri uri,
        bool sameOrigin,
        bool omitRange = false,
        bool omitIfRange = false)
    {
        // An HttpRequestMessage can be sent only once, so every retry builds a new one.
        var request = new HttpRequestMessage(HttpMethods.IsHead(Request.Method) ? HttpMethod.Head : HttpMethod.Get, uri);
        if (sameOrigin)
        {
            foreach (var header in target.Headers)
            {
                if (OutboundHttpSecurity.IsAllowedProxyRequestHeader(header.Key, header.Value))
                {
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
        }

        if (!omitRange && !target.IsManifest && Request.Headers.TryGetValue("Range", out var range))
        {
            var rangeValue = range.ToString();
            if (OutboundHttpSecurity.IsHeaderValueSafe(rangeValue))
            {
                request.Headers.Remove("Range");
                request.Headers.TryAddWithoutValidation("Range", rangeValue);
            }
        }
        if (!omitRange && !omitIfRange && !target.IsManifest && Request.Headers.TryGetValue("If-Range", out var ifRange))
        {
            var ifRangeValue = ifRange.ToString();
            if (OutboundHttpSecurity.IsHeaderValueSafe(ifRangeValue))
            {
                request.Headers.Remove("If-Range");
                request.Headers.TryAddWithoutValidation("If-Range", ifRangeValue);
            }
        }
        return request;
    }

    private async Task<StreamCandidate?> TryRecoverAsync(StreamRecoveryKey key, CancellationToken cancellationToken)
    {
        try
        {
            return await resolver!.RecoverAsync(key, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException)
        {
            logger.LogWarning("[Mediarow] Could not re-resolve an expired relayed source ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }
}
