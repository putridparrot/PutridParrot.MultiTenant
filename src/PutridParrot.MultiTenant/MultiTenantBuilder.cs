using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PutridParrot.MultiTenant;

/// <summary>Configures multi-tenancy. The other packages add their options to it as extension methods.</summary>
public sealed class MultiTenantBuilder(IServiceCollection services)
{
    /// <summary>The application's services.</summary>
    public IServiceCollection Services { get; } = services;
}

/// <summary>Registers multi-tenancy.</summary>
public static class MultiTenantServiceCollectionExtensions
{
    /// <summary>Adds the scoped <see cref="ITenantContext"/>, the <see cref="ITenantScopeFactory"/> and the tenant caches.</summary>
    public static MultiTenantBuilder AddMultiTenant(this IServiceCollection services, Action<MultiTenantBuilder>? configure = null)
    {
        services.AddLogging();
        services.TryAddScoped<TenantContext>();
        services.TryAddScoped<ITenantContext>(provider => provider.GetRequiredService<TenantContext>());
        services.TryAddSingleton<ITenantScopeFactory, TenantScopeFactory>();

        // Made by hand, so an app without one of these caches can still validate its services.
        services.TryAddScoped(provider => new TenantHybridCache(provider.GetRequiredService<HybridCache>(), provider.GetRequiredService<ITenantContext>()));
        services.TryAddScoped(provider => new TenantDistributedCache(provider.GetRequiredService<IDistributedCache>(), provider.GetRequiredService<ITenantContext>()));
        services.TryAddScoped(provider => new TenantMemoryCache(provider.GetRequiredService<IMemoryCache>(), provider.GetRequiredService<ITenantContext>()));

        var builder = new MultiTenantBuilder(services);
        configure?.Invoke(builder);
        return builder;
    }
}
