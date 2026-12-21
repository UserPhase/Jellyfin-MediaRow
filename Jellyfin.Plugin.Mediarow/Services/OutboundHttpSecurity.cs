using System.Buffers;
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

    private sealed record ParsedTrustedList(string Raw, (string Host, int? Port)[] Entries);

    private static ParsedTrustedList? _cachedConfigTrustedList;
    private static ParsedTrustedList? _cachedEnvTrustedList;

    public static bool IsTrustedPrivateHost(string? host, int? port = null)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalizedHost = host.Trim().Trim('[', ']');
        var config = MediarowPlugin.Instance?.Configuration;

        var configuredAllowlist = config?.TrustedStreamProxyHosts;
        var envAllowlist = Environment.GetEnvironmentVariable("MEDIAROW_TRUSTED_STREAM_PROXY_HOSTS");
        if (MatchesTrustedList(configuredAllowlist, ref _cachedConfigTrustedList, normalizedHost, port) ||
            MatchesTrustedList(envAllowlist, ref _cachedEnvTrustedList, normalizedHost, port))
        {
            return true;
        }

        var allowAioOrigin = config?.AllowConfiguredAioStreamsOrigin == true ||
            string.Equals(Environment.GetEnvironmentVariable("MEDIAROW_ALLOW_AIOSTREAMS_ORIGIN"), "1", StringComparison.Ordinal);
        if (allowAioOrigin &&
            !string.IsNullOrWhiteSpace(config?.AIOStreamsUrl) &&
            Uri.TryCreate(config.AIOStreamsUrl.Trim(), UriKind.Absolute, out var aioUri) &&
            aioUri.Scheme is "http" or "https" &&
            string.Equals(aioUri.DnsSafeHost, normalizedHost, StringComparison.OrdinalIgnoreCase) &&
            (!port.HasValue || port.Value == aioUri.Port))
        {
            return true;
        }

        return false;
    }

    private static bool MatchesTrustedList(string? rawList, ref ParsedTrustedList? cacheSlot, string normalizedHost, int? port)
    {
        if (string.IsNullOrWhiteSpace(rawList))
        {
            return false;
        }

        var parsed = Volatile.Read(ref cacheSlot);
        if (parsed == null || !string.Equals(parsed.Raw, rawList, StringComparison.Ordinal))
        {
            var entries = new List<(string Host, int? Port)>();
            foreach (var rawEntry in rawList.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (TryParseTrustedEntry(rawEntry, out var entryHost, out var entryPort))
                {
                    entries.Add((entryHost, entryPort));
                }
            }

            parsed = new ParsedTrustedList(rawList, entries.ToArray());
            Volatile.Write(ref cacheSlot, parsed);
        }

        foreach (var (entryHost, entryPort) in parsed.Entries)
        {
            if (string.Equals(entryHost, normalizedHost, StringComparison.OrdinalIgnoreCase) &&
                (!entryPort.HasValue || !port.HasValue || entryPort.Value == port.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseTrustedEntry(string entry, out string host, out int? port)
    {
        host = string.Empty;
        port = null;
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        var trimmed = entry.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") ||
                string.IsNullOrWhiteSpace(uri.DnsSafeHost))
            {
                return false;
            }

            host = uri.DnsSafeHost;
            port = uri.Port;
            return true;
        }

        // Bare host, IP literal, [ipv6]:port, or host:port
        if (IPAddress.TryParse(trimmed.Trim('[', ']'), out var bareIp))
        {
            host = bareIp.ToString();
            return true;
        }

        if (Uri.TryCreate("http://" + trimmed, UriKind.Absolute, out var synthetic) &&
            !string.IsNullOrWhiteSpace(synthetic.DnsSafeHost))
        {
            host = synthetic.DnsSafeHost;
            if (!synthetic.IsDefaultPort || trimmed.EndsWith(":80", StringComparison.Ordinal))
            {
                port = synthetic.Port;
            }

            return true;
        }

        return false;
    }

    public static bool IsAllowedRasterImageContentType(string? mediaType) =>
        !string.IsNullOrWhiteSpace(mediaType) && AllowedImageContentTypes.Contains(mediaType.Trim());

    public static bool IsHeaderSyntacticallyValid(string? name, string? value)
    {
        if (string.IsNullOrWhiteSpace(name) || value == null)
        {
            return false;
        }

        return !name.Any(character => !char.IsAsciiLetterOrDigit(character) && !"!#$%&'*+-.^_`|~".Contains(character)) &&
            !value.Any(character => character is '\r' or '\n');
    }

    public static bool IsAllowedProxyRequestHeader(string? name, string? value)
    {
        if (!IsHeaderSyntacticallyValid(name, value))
        {
            return false;
        }

        if (ForbiddenProxyHeaders.Contains(name!) ||
            name!.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) ||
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

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            var allowLoopback = allowLoopbackOverride ?? AllowLoopbackOutbound();
            if (!allowLoopback && !IsTrustedPrivateHost(host, candidate.Port))
            {
                return false;
            }
        }
        else if (IPAddress.TryParse(host, out var ip))
        {
            var allowLoopback = allowLoopbackOverride ?? AllowLoopbackOutbound();
            var trustedPrivate = IsTrustedPrivateHost(host, candidate.Port);
            if (IsBlockedAddress(ip, allowLoopback: allowLoopback || trustedPrivate, allowPrivate: trustedPrivate))
            {
                return false;
            }
        }

        uri = candidate;
        return true;
    }

    public static bool IsBlockedAddress(IPAddress address, bool allowLoopback = false, bool allowPrivate = false)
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
            if (a == 0) return true;                                  // 0.0.0.0/8 (always blocked)
            if (a == 169 && b == 254) return true;                    // 169.254.0.0/16 (link-local / cloud metadata — always blocked)
            if (a == 192 && b == 0 && c == 0) return true;            // 192.0.0.0/24 (always blocked)
            if (a >= 224) return true;                                // multicast & reserved/broadcast (always blocked)
            if (a == 127) return !allowLoopback;                      // 127.0.0.0/8 (loopback)
            if (a == 10) return !allowPrivate;                        // 10.0.0.0/8 (RFC1918)
            if (a == 100 && b is >= 64 and <= 127) return !allowPrivate; // 100.64.0.0/10 (CGNAT / Tailscale)
            if (a == 172 && b is >= 16 and <= 31) return !allowPrivate;  // 172.16.0.0/12 (RFC1918 / Docker)
            if (a == 192 && b == 168) return !allowPrivate;           // 192.168.0.0/16 (RFC1918)
            if (a == 198 && b is 18 or 19) return !allowPrivate;      // 198.18.0.0/15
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

            if (bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0x80) return true; // fe80::/10 (link-local — always blocked)
            if (bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0xc0) return true; // fec0::/10 (site-local — always blocked)
            if (bytes[0] == 0xff) return true;                               // ff00::/8 (multicast — always blocked)
            if ((bytes[0] & 0xfe) == 0xfc) return !allowPrivate;             // fc00::/7 (ULA)

            // NAT64 well-known prefix 64:ff9b::/96 embeds an IPv4 address in the final 4 bytes.
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b &&
                bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0 &&
                bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
            {
                var embedded = new IPAddress(bytes[12..16]);
                return IsBlockedAddress(embedded, allowLoopback, allowPrivate);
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
                var trustedPrivate = IsTrustedPrivateHost(host, context.DnsEndPoint.Port);
                if (!allowLoopback && !trustedPrivate &&
                    (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                     host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)))
                {
                    throw PolicyRejected("Outbound connection to localhost is blocked.");
                }

                IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
                if (addresses.Length == 0 ||
                    addresses.Any(address => IsBlockedAddress(address, allowLoopback: allowLoopback || trustedPrivate, allowPrivate: trustedPrivate)))
                {
                    throw PolicyRejected("Outbound connection to a private or blocked address was rejected.");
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
        bool? allowLoopbackOverride = null,
        bool skipInitialValidation = false)
    {
        Uri currentUri;
        if (skipInitialValidation)
        {
            currentUri = initialUri;
        }
        else if (!TryValidateUri(initialUri, out currentUri, allowLoopbackOverride))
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
        using var buffer = await ReadBoundedBufferAsync(content, maxBytes, readTimeout, cancellationToken).ConfigureAwait(false);
        if (buffer.TryGetBuffer(out var segment) && segment.Offset == 0 && segment.Array != null && segment.Count == segment.Array.Length)
        {
            return segment.Array;
        }

        return buffer.ToArray();
    }

    public static async Task<string> ReadBoundedStringAsync(
        HttpContent content,
        int maxBytes,
        TimeSpan readTimeout,
        CancellationToken cancellationToken)
    {
        using var buffer = await ReadBoundedBufferAsync(content, maxBytes, readTimeout, cancellationToken).ConfigureAwait(false);
        return buffer.TryGetBuffer(out var segment)
            ? Encoding.UTF8.GetString(segment.AsSpan())
            : Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task<MemoryStream> ReadBoundedBufferAsync(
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
        var initialCapacity = content.Headers.ContentLength is long declaredLength && declaredLength > 0
            ? (int)Math.Min(declaredLength, Math.Min(maxBytes, 256 * 1024))
            : 4096;
        var buffer = new MemoryStream(initialCapacity);
        var chunk = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            await using var stream = await content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            long total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(chunk.AsMemory(0, 16384), timeoutCts.Token).ConfigureAwait(false);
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

            return buffer;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            buffer.Dispose();
            throw new HttpRequestException("Timed out while reading upstream response body.", null, HttpStatusCode.GatewayTimeout);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;
}
