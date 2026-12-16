using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;

namespace PutridParrot.MultiTenant;

/// <summary>
/// The app's <see cref="HybridCache"/>, kept separate for each tenant: the same key is a different entry for each.
/// Throws a <see cref="TenantException"/> when there is no current tenant. Keep what tenants share in the ordinary cache.
/// </summary>
/// <remarks>Tags are per tenant too: removing the tag <c>*</c> removes everything the current tenant has cached here, and nothing else.</remarks>
public sealed class TenantHybridCache(HybridCache cache, ITenantContext tenant) : HybridCache
{
    /// <inheritdoc />
    public override ValueTask<T> GetOrCreateAsync<TState, T>(string key, TState state, Func<TState, CancellationToken, ValueTask<T>> factory,
        HybridCacheEntryOptions? options = null, IEnumerable<string>? tags = null, CancellationToken cancellationToken = default) =>
        cache.GetOrCreateAsync(Key(key), state, factory, options, Tags(tags), cancellationToken);

    /// <inheritdoc />
    public override ValueTask SetAsync<T>(string key, T value, HybridCacheEntryOptions? options = null, IEnumerable<string>? tags = null,
        CancellationToken cancellationToken = default) =>
        cache.SetAsync(Key(key), value, options, Tags(tags), cancellationToken);

    /// <inheritdoc />
    public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) =>
        cache.RemoveAsync(Key(key), cancellationToken);

    /// <inheritdoc />
    public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) =>
        cache.RemoveByTagAsync(tag == "*" ? TenantCacheKey.All(tenant) : Key(tag), cancellationToken);

    private string Key(string key) => TenantCacheKey.For(tenant, key);

    private string[] Tags(IEnumerable<string>? tags) => [TenantCacheKey.All(tenant), .. (tags ?? []).Select(Key)];
}

/// <summary>
/// The app's <see cref="IDistributedCache"/>, kept separate for each tenant: the same key is a different entry for each.
/// Throws a <see cref="TenantException"/> when there is no current tenant. Keep what tenants share in the ordinary cache.
/// </summary>
public sealed class TenantDistributedCache(IDistributedCache cache, ITenantContext tenant) : IDistributedCache
{
    /// <inheritdoc />
    public byte[]? Get(string key) => cache.Get(Key(key));

    /// <inheritdoc />
    public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => cache.GetAsync(Key(key), token);

    /// <inheritdoc />
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => cache.Set(Key(key), value, options);

    /// <inheritdoc />
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
        cache.SetAsync(Key(key), value, options, token);

    /// <inheritdoc />
    public void Refresh(string key) => cache.Refresh(Key(key));

    /// <inheritdoc />
    public Task RefreshAsync(string key, CancellationToken token = default) => cache.RefreshAsync(Key(key), token);

    /// <inheritdoc />
    public void Remove(string key) => cache.Remove(Key(key));

    /// <inheritdoc />
    public Task RemoveAsync(string key, CancellationToken token = default) => cache.RemoveAsync(Key(key), token);

    private string Key(string key) => TenantCacheKey.For(tenant, key);
}

/// <summary>
/// The app's <see cref="IMemoryCache"/>, kept separate for each tenant: the same key is a different entry for each.
/// Throws a <see cref="TenantException"/> when there is no current tenant. Keep what tenants share in the ordinary cache.
/// </summary>
public sealed class TenantMemoryCache(IMemoryCache cache, ITenantContext tenant) : IMemoryCache
{
    /// <inheritdoc />
    public ICacheEntry CreateEntry(object key) => cache.CreateEntry(Key(key));

    /// <inheritdoc />
    public bool TryGetValue(object key, out object? value) => cache.TryGetValue(Key(key), out value);

    /// <inheritdoc />
    public void Remove(object key) => cache.Remove(Key(key));

    /// <summary>Does nothing: the app's cache outlives this.</summary>
    public void Dispose() { }

    private TenantKey Key(object key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new(TenantCacheKey.Require(tenant), key);
    }

    private sealed record TenantKey(Guid TenantId, object Key);
}

internal static class TenantCacheKey
{
    // The id has a fixed length, so no key of one tenant's can spell another's.
    public static string For(ITenantContext tenant, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return $"tenant:{Require(tenant):N}:{key}";
    }

    public static string All(ITenantContext tenant) => $"tenant:{Require(tenant):N}";

    public static Guid Require(ITenantContext tenant) => tenant.TenantId
        ?? throw new TenantException("Can't use a tenant's cache: there is no current tenant. Use the ordinary cache for what tenants share.");
}
