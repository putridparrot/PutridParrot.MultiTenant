using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace PutridParrot.MultiTenant.EntityFrameworkCore;

/// <summary>Adds multi-tenancy to Entity Framework Core contexts.</summary>
public static class MultiTenantEntityFrameworkCoreExtensions
{
    /// <summary>Guards <typeparamref name="TContext"/>. Register the context itself with <c>AddDbContext</c> as usual, before or after this.</summary>
    public static MultiTenantBuilder AddEntityFrameworkCore<TContext>(this MultiTenantBuilder builder)
        where TContext : DbContext, ITenantDbContext
    {
        builder.Services.ConfigureDbContext<TContext>(options => options.UseMultiTenant());
        return builder;
    }

    /// <summary>The same for a context created by hand, as tests and design-time factories do.</summary>
    public static DbContextOptionsBuilder UseMultiTenant(this DbContextOptionsBuilder options)
    {
        if (options.Options.FindExtension<TenantOptionsExtension>() is not null)
            return options;

        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(new TenantOptionsExtension());
        return options.AddInterceptors(TenantGuardInterceptor.Instance);
    }
}
