using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Controller;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>Private loopback tickets let Jellyfin probe streams requiring arbitrary HTTP headers.</summary>
public sealed partial class AioStreamsHttpRelay(IMemoryCache cache, IServerApplicationHost host)
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _childrenByParent = new(StringComparer.Ordinal);

    [GeneratedRegex("URI=\"([^\"]+)\"")]
    private static partial Regex ManifestUriRegex();

    public string BaseUrl => host.GetApiUrlForLocalAccess(IPAddress.Loopback, allowHttps: false).TrimEnd('/');

    public string Register(
        string url,
        IReadOnlyDictionary<string, string> headers,
        bool isManifest = false,
        StreamRecoveryKey? recovery = null,
        string? parentTicket = null,
        string? playId = null)
    {
        if (!OutboundHttpSecurity.TryValidateUri(url, out var parsedUri))
        {
            throw new InvalidOperationException("The relayed stream URI is invalid or targets a blocked address.");
        }

        var safeHeaders = FilterHeaders(headers);
        var parentRaw = string.IsNullOrWhiteSpace(parentTicket) ? null : parentTicket.Split('.', 2)[0];
        return RegisterValidated(parsedUri, safeHeaders, precomputedHeaderIdentity: null, BaseUrl, isManifest, recovery, parentRaw, playId);
    }

    private string RegisterValidated(
        Uri parsedUri,
        IReadOnlyDictionary<string, string> safeHeaders,
        string? precomputedHeaderIdentity,
        string baseUrl,
        bool isManifest,
        StreamRecoveryKey? recovery,
        string? parentRaw,
        string? playId)
    {
        string? identity = null;
        string ticket;

        if (recovery != null)
        {
            // Each active playback session receives its own isolated ticket so one viewer closing
            // playback never revokes another concurrent viewer's active stream for the same release.
            ticket = Guid.NewGuid().ToString("N");
        }
        else
        {
            var headerIdentity = precomputedHeaderIdentity ?? BuildHeaderIdentitySuffix(safeHeaders);
            var identityInput = (parentRaw != null ? parentRaw + "\n" : string.Empty) +
                parsedUri.AbsoluteUri + "\n" +
                headerIdentity;
            identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identityInput)));
            if (!cache.TryGetValue<string>("aio-relay-id:" + identity, out var existingTicket) || existingTicket == null)
            {
                ticket = Guid.NewGuid().ToString("N");
                cache.Set("aio-relay-id:" + identity, ticket, TimeSpan.FromHours(6));
            }
            else
            {
                ticket = existingTicket;
            }
        }

        // Re-registering a URL (e.g. while rewriting a manifest) keeps the recovery key and play ID of its existing/parent ticket.
        var existingTarget = Get(ticket);
        recovery ??= existingTarget?.Recovery;
        playId ??= existingTarget?.PlayId ?? (parentRaw != null ? Get(parentRaw)?.PlayId : null);
        Store(ticket, new RelayTarget(parsedUri.AbsoluteUri, safeHeaders,
            isManifest || parsedUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase), recovery, identity, playId));

        if (parentRaw != null && !string.Equals(parentRaw, ticket, StringComparison.Ordinal))
        {
            var children = _childrenByParent.GetOrAdd(parentRaw, static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
            children.TryAdd(ticket, 0);
        }

        var extension = Path.GetExtension(parsedUri.AbsolutePath);
        if (extension.Length > 12 || extension.Skip(1).Any(character => !char.IsAsciiLetterOrDigit(character)))
        {
            extension = string.Empty;
        }
        if (isManifest && extension.Length == 0) extension = ".m3u8";
        // FFmpeg validates HLS segment extensions before requesting their content.
        return $"{baseUrl}/Mediarow/AIOStreams/Source/{ticket}{extension}";
    }

    private static IReadOnlyDictionary<string, string> FilterHeaders(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.Count == 0)
        {
            return FrozenDictionary<string, string>.Empty;
        }

        var safeHeaders = new Dictionary<string, string>(headers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            if (OutboundHttpSecurity.IsAllowedProxyRequestHeader(header.Key, header.Value))
            {
                safeHeaders[header.Key] = header.Value;
            }
        }

        return safeHeaders.Count == 0 ? FrozenDictionary<string, string>.Empty : safeHeaders;
    }

    private static string BuildHeaderIdentitySuffix(IReadOnlyDictionary<string, string> safeHeaders) =>
        safeHeaders.Count == 0
            ? string.Empty
            : string.Join("\n", safeHeaders.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => $"{pair.Key}:{pair.Value}"));

    public RelayTarget? Get(string ticket) => cache.TryGetValue<RelayTarget>("aio-relay:" + ticket.Split('.', 2)[0], out var target) ? target : null;

    /// <summary>Points an existing ticket at a freshly resolved URL, so players holding the ticket keep working.</summary>
    public void Replace(string ticket, RelayTarget target) => Store(ticket.Split('.', 2)[0], target);

    /// <summary>Revokes an active relay ticket, its lookup alias, and any rewritten child HLS tickets when a stream closes.</summary>
    public void Revoke(string ticket)
    {
        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        queue.Enqueue(ticket.Split('.', 2)[0]);

        while (queue.Count > 0)
        {
            var raw = queue.Dequeue();
            if (!visited.Add(raw))
            {
                continue;
            }

            if (cache.TryGetValue<RelayTarget>("aio-relay:" + raw, out var target) && !string.IsNullOrEmpty(target?.Identity))
            {
                cache.Remove("aio-relay-id:" + target.Identity);
            }

            cache.Remove("aio-relay:" + raw);

            if (_childrenByParent.TryRemove(raw, out var children))
            {
                foreach (var child in children.Keys)
                {
                    queue.Enqueue(child);
                }
            }
        }
    }

    public void RevokeUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        var prefix = BaseUrl + "/Mediarow/AIOStreams/Source/";
        if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            Revoke(url[prefix.Length..]);
        }
    }

    private void Store(string ticket, RelayTarget target)
    {
        var options = new MemoryCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromHours(6),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1)
        };
        options.RegisterPostEvictionCallback((key, _, _, _) =>
        {
            if (key is string cacheKey && cacheKey.StartsWith("aio-relay:", StringComparison.Ordinal))
            {
                _childrenByParent.TryRemove(cacheKey["aio-relay:".Length..], out _);
            }
        });
        cache.Set("aio-relay:" + ticket, target, options);
    }

    public string RewriteManifest(string manifest, Uri origin, IReadOnlyDictionary<string, string> headers, string? parentTicket = null)
    {
        int registeredEntries = 0;
        var baseUrl = BaseUrl;
        var parentRaw = string.IsNullOrWhiteSpace(parentTicket) ? null : parentTicket.Split('.', 2)[0];
        var parentPlayId = parentRaw != null ? Get(parentRaw)?.PlayId : null;
        var sameOriginHeaders = FilterHeaders(headers);
        var sameOriginHeaderIdentity = BuildHeaderIdentitySuffix(sameOriginHeaders);

        string Resolve(string value)
        {
            if (++registeredEntries > OutboundHttpSecurity.MaxManifestEntries)
            {
                throw new InvalidOperationException("The HLS manifest exceeded the maximum allowed entries.");
            }

            if (!Uri.TryCreate(origin, value, out var uri) ||
                !OutboundHttpSecurity.TryValidateUri(uri, out var validated))
            {
                throw new InvalidOperationException("The HLS manifest contains an unsupported or blocked media URI.");
            }

            // Never leak origin credentials or custom proxy headers across origins in a manifest.
            var sameOrigin = OutboundHttpSecurity.IsSameOrigin(origin, validated);
            return RegisterValidated(
                validated,
                sameOrigin ? sameOriginHeaders : FrozenDictionary<string, string>.Empty,
                sameOrigin ? sameOriginHeaderIdentity : string.Empty,
                baseUrl,
                isManifest: false,
                recovery: null,
                parentRaw: parentRaw,
                playId: parentPlayId);
        }

        return string.Join("\n", manifest.Split('\n').Select(line =>
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) return line;
            if (trimmed.StartsWith('#'))
            {
                return line.Contains("URI=\"", StringComparison.Ordinal)
                    ? ManifestUriRegex().Replace(line, match => $"URI=\"{Resolve(match.Groups[1].Value)}\"")
                    : line;
            }

            return Resolve(trimmed);
        }));
    }

    public sealed record RelayTarget(
        string Url,
        IReadOnlyDictionary<string, string> Headers,
        bool IsManifest,
        StreamRecoveryKey? Recovery = null,
        string? Identity = null,
        string? PlayId = null);
}
