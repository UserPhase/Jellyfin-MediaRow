using System.Net;
using System.Net.Sockets;
using System.Text;
using Jellyfin.Plugin.Mediarow.Api;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Shared SSRF, redirect, header, content-type, and bounded-read guards for outbound proxy/relay requests.
/// </summary>
public static class OutboundHttpSecurity
{
    public const string RelayClientName = nameof(AioStreamsSourceController);
    public const string ImageClientName = "MediarowImageProxy";
    public const string ProbeClientName = nameof(HttpStreamHealthProbe);

    public const int MaxRedirects = 5;
    public const int MaxManifestBytes = 2 * 1024 * 1024;
    public const int MaxManifestEntries = 5000;
    public const int MaxImageBytes = 10 * 1024 * 1024;

    public static readonly TimeSpan RelayHeaderTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ManifestReadTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ImageRequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly HashSet<string> AllowedImageContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/png",
        "image/webp",
        "image/gif",
        "image/avif",
        "image/bmp"
    };

    private static readonly HashSet<string> ForbiddenProxyHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        "Connection",
        "Keep-Alive",
        "Transfer-Encoding",
        "TE",
        "Trailer",
        "Upgrade",
        "Content-Length",
        "Forwarded",
        "X-Real-IP"
    };

    public static bool AllowLoopbackOutbound() =>
        MediarowPlugin.Instance?.Configuration.AllowLoopbackOutboundForTesting == true ||
        string.Equals(Environment.GetEnvironmentVariable("MEDIAROW_ALLOW_LOOPBACK_OUTBOUND"), "1", StringComparison.Ordinal);

    public static bool IsAllowedRasterImageContentType(string? mediaType) =>
        !string.IsNullOrWhiteSpace(mediaType) && AllowedImageContentTypes.Contains(mediaType.Trim());

    public static bool IsAllowedProxyRequestHeader(string? name, string? value)
    {
        if (string.IsNullOrWhiteSpace(name) || value == null)
        {
            return false;
        }

        if (name.Any(character => !char.IsAsciiLetterOrDigit(character) && !"!#$%&'*+-.^_`|~".Contains(character)) ||
            value.Any(character => character is '\r' or '\n'))
        {
            return false;
        }

        if (ForbiddenProxyHeaders.Contains(name) ||
            name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static bool IsHeaderValueSafe(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Any(character => character is '\r' or '\n');

    public static bool IsSameOrigin(Uri left, Uri right) =>
        string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.DnsSafeHost, right.DnsSafeHost, StringComparison.OrdinalIgnoreCase) &&
        left.Port == right.Port;

    public static bool TryValidateUri(string? rawUrl, out Uri uri, bool? allowLoopbackOverride = null)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        return TryValidateUri(parsed, out uri, allowLoopbackOverride);
    }

    public static bool TryValidateUri(Uri? candidate, out Uri uri, bool? allowLoopbackOverride = null)
    {
        uri = null!;
        if (candidate == null || !candidate.IsAbsoluteUri ||
            candidate.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(candidate.UserInfo))
        {
            return false;
        }

        var host = candidate.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var allowLoopback = allowLoopbackOverride ?? AllowLoopbackOutbound();
        if (!allowLoopback &&
            (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
             host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip) && IsBlockedAddress(ip, allowLoopback))
        {
            return false;
        }

        uri = candidate;
        return true;
    }

    public static bool IsBlockedAddress(IPAddress address, bool allowLoopback = false)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return !allowLoopback;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (!address.TryWriteBytes(bytes, out _))
            {
                return true;
            }

            byte a = bytes[0];
            byte b = bytes[1];
            byte c = bytes[2];
            if (a == 0) return true;                                  // 0.0.0.0/8
            if (a == 10) return true;                                 // 10.0.0.0/8 (RFC1918)
            if (a == 100 && b is >= 64 and <= 127) return true;       // 100.64.0.0/10 (CGNAT)
            if (a == 127) return !allowLoopback;                      // 127.0.0.0/8 (loopback)
            if (a == 169 && b == 254) return true;                    // 169.254.0.0/16 (link-local / metadata)
            if (a == 172 && b is >= 16 and <= 31) return true;        // 172.16.0.0/12 (RFC1918)
            if (a == 192 && b == 0 && c == 0) return true;            // 192.0.0.0/24
            if (a == 192 && b == 168) return true;                    // 192.168.0.0/16 (RFC1918)
            if (a == 198 && b is 18 or 19) return true;               // 198.18.0.0/15
            if (a >= 224) return true;                                // multicast & reserved/broadcast
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any))
            {
                return true;
            }

            Span<byte> bytes = stackalloc byte[16];
            if (!address.TryWriteBytes(bytes, out _))
            {
                return true;
            }

            if ((bytes[0] & 0xfe) == 0xfc) return true;                                 // fc00::/7 (ULA)
            if (bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0x80) return true;             // fe80::/10 (link-local)
            if (bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0xc0) return true;             // fec0::/10 (site-local)
            if (bytes[0] == 0xff) return true;                                          // ff00::/8 (multicast)

            // NAT64 well-known prefix 64:ff9b::/96 embeds an IPv4 address in the final 4 bytes.
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b &&
                bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0 &&
                bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
            {
                var embedded = new IPAddress(bytes[12..16]);
                return IsBlockedAddress(embedded, allowLoopback);
            }

            return false;
        }

        return true;
    }

    public static SocketsHttpHandler CreateHardenedHandler(Func<bool>? allowLoopbackProvider = null)
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var allowLoopback = allowLoopbackProvider?.Invoke() ?? AllowLoopbackOutbound();
                var host = context.DnsEndPoint.Host;
                if (!allowLoopback &&
                    (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                     host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new HttpRequestException("Outbound connection to localhost is blocked.");
                }

                IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
                if (addresses.Length == 0 || addresses.Any(address => IsBlockedAddress(address, allowLoopback)))
                {
                    throw new HttpRequestException("Outbound connection to a private or blocked address was rejected.");
                }

                Exception? lastError = null;
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
                    {
                        socket.Dispose();
                        lastError = ex;
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }

                throw new HttpRequestException("Could not connect to validated outbound host.", lastError);
            }
        };
    }

    private const string PolicyRejectionKey = "Mediarow.PolicyRejected";

    public static bool IsPolicyRejection(HttpRequestException exception) =>
        exception.Data.Contains(PolicyRejectionKey);

    private static HttpRequestException PolicyRejected(string message)
    {
        var ex = new HttpRequestException(message);
        ex.Data[PolicyRejectionKey] = true;
        return ex;
    }

    public static async Task<(HttpResponseMessage Response, Uri EffectiveUri)> SendWithValidatedRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        Func<Uri, bool, HttpRequestMessage> createRequest,
        TimeSpan headerTimeout,
        CancellationToken cancellationToken,
        bool? allowLoopbackOverride = null)
    {
        if (!TryValidateUri(initialUri, out var currentUri, allowLoopbackOverride))
        {
            throw PolicyRejected("The outbound URL is invalid or targets a blocked address.");
        }

        var originUri = currentUri;
        for (int redirectCount = 0; ; redirectCount++)
        {
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headerCts.CancelAfter(headerTimeout);
            using var request = createRequest(currentUri, IsSameOrigin(originUri, currentUri));
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && headerCts.IsCancellationRequested)
            {
                throw new HttpRequestException("The upstream host timed out before sending response headers.", null, HttpStatusCode.GatewayTimeout);
            }

            if (!IsRedirectStatus(response.StatusCode) || response.Headers.Location == null)
            {
                return (response, currentUri);
            }

            var location = response.Headers.Location;
            response.Dispose();

            if (redirectCount >= MaxRedirects)
            {
                throw PolicyRejected("The upstream host exceeded the maximum allowed redirects.");
            }

            if (!Uri.TryCreate(currentUri, location, out var nextUri) ||
                !TryValidateUri(nextUri, out currentUri, allowLoopbackOverride))
            {
                throw PolicyRejected("The upstream redirect targeted an invalid or blocked address.");
            }
        }
    }

    public static async Task<byte[]> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        TimeSpan readTimeout,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long declared && declared > maxBytes)
        {
            throw new InvalidOperationException($"Upstream response exceeded the maximum allowed size of {maxBytes} bytes.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(readTimeout);
        try
        {
            await using var stream = await content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream(content.Headers.ContentLength is > 0 and <= 65536
                ? (int)content.Headers.ContentLength.Value
                : 4096);
            var chunk = new byte[16384];
            long total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(chunk, timeoutCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > maxBytes)
                {
                    throw new InvalidOperationException($"Upstream response exceeded the maximum allowed size of {maxBytes} bytes.");
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new HttpRequestException("Timed out while reading upstream response body.", null, HttpStatusCode.GatewayTimeout);
        }
    }

    public static async Task<string> ReadBoundedStringAsync(
        HttpContent content,
        int maxBytes,
        TimeSpan readTimeout,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedBytesAsync(content, maxBytes, readTimeout, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private static bool IsRedirectStatus(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;
}
