using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Dedicated byte-bounded in-memory cache for proxied poster images so large raster buffers
/// cannot grow Jellyfin's shared <see cref="IMemoryCache"/> without limit.
/// </summary>
public sealed class BoundedImageCache : IDisposable
{
    public const long DefaultMaxTotalBytes = 64L * 1024 * 1024;
    public const int DefaultMaxEntryBytes = 2 * 1024 * 1024;

    private readonly MemoryCache _cache;

    public BoundedImageCache(long maxTotalBytes = DefaultMaxTotalBytes, int maxEntryBytes = DefaultMaxEntryBytes)
    {
        MaxTotalBytes = Math.Max(1, maxTotalBytes);
        MaxEntryBytes = Math.Max(1, maxEntryBytes);
        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = MaxTotalBytes
        });
    }

    public long MaxTotalBytes { get; }

    public int MaxEntryBytes { get; }

    public int Count => _cache.Count;

    public bool TryGet(string key, out (byte[] Data, string ContentType) value) =>
        _cache.TryGetValue(key, out value);

    public bool Set(string key, byte[] data, string contentType, TimeSpan slidingExpiration, TimeSpan absoluteExpiration)
    {
        if (string.IsNullOrEmpty(key) || data.Length == 0 || data.Length > MaxEntryBytes || data.Length > MaxTotalBytes)
        {
            return false;
        }

        _cache.Set(key, (data, contentType), new MemoryCacheEntryOptions
        {
            Size = data.Length,
            SlidingExpiration = slidingExpiration,
            AbsoluteExpirationRelativeToNow = absoluteExpiration
        });
        return true;
    }

    public int CompactExpired()
    {
        var keys = _cache.Keys.OfType<string>().ToArray();
        foreach (var key in keys)
        {
            _cache.TryGetValue(key, out _);
        }

        return keys.Length;
    }

    public void Dispose() => _cache.Dispose();
}
