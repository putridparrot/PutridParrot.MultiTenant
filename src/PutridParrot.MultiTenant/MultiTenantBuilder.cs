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
    /// <summary>Adds the scoped <see cref="ITenantContext"/> and the <see cref="ITenantScopeFactory"/>.</summary>
    public static MultiTenantBuilder AddMultiTenant(this IServiceCollection services, Action<MultiTenantBuilder>? configure = null)
    {
        services.AddLogging();
        services.TryAddScoped<TenantContext>();
        services.TryAddScoped<ITenantContext>(provider => provider.GetRequiredService<TenantContext>());
        services.TryAddSingleton<ITenantScopeFactory, TenantScopeFactory>();

        var builder = new MultiTenantBuilder(services);
        configure?.Invoke(builder);
        return builder;
    }
}
