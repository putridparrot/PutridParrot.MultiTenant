using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace PutridParrot.MultiTenant.EntityFrameworkCore;

/// <summary>Marks a context as multi-tenant, and refuses set-ups that would silently leave tenants unseparated.</summary>
internal sealed class TenantOptionsExtension : IDbContextOptionsExtension
{
    public DbContextOptionsExtensionInfo Info => field ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) =>
        new EntityFrameworkServicesBuilder(services).TryAdd<IConventionSetPlugin, TenantFilterCheckPlugin>();

    // EF Core skips this if it already has internal services for like options, from any context. So AddEntityFrameworkCore
    // checks for a pool as well, and so does building the model, for a pool made by hand.
    public void Validate(IDbContextOptions options) => RefusePooling(options);

    internal static void RefusePooling(IDbContextOptions options)
    {
        if (options.FindExtension<CoreOptionsExtension>()?.MaxPoolSize is not null)
            throw PoolingRefused();
    }

    internal static InvalidOperationException PoolingRefused() => new(
        "A multi-tenant DbContext can't be pooled: a pooled context keeps the tenant context it was created with. Use AddDbContext instead of AddDbContextPool.");

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;
        public override string LogFragment => "MultiTenant ";
        public override int GetServiceProviderHashCode() => 0;
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;
        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) => debugInfo["MultiTenant"] = "1";
    }
}

internal sealed class TenantFilterCheckPlugin(IDbContextOptions options) : IConventionSetPlugin
{
    public ConventionSet ModifyConventions(ConventionSet conventionSet)
    {
        TenantOptionsExtension.RefusePooling(options);
        conventionSet.ModelFinalizingConventions.Add(new TenantFilterCheck());
        conventionSet.ModelFinalizingConventions.Add(new TenantForeignKeyCheck());
        return conventionSet;
    }
}

/// <summary>Fails when a tenant-owned entity has no tenant filter, so a forgotten ApplyTenantFilters call can't go unnoticed.</summary>
internal sealed class TenantFilterCheck : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        foreach (var entity in modelBuilder.Metadata.GetEntityTypes())
        {
            if (entity.IsOwned() || !typeof(ITenantOwned).IsAssignableFrom(entity.ClrType))
                continue;

            var root = entity.GetRootType();
            if (root.FindDeclaredQueryFilter(TenantFilter.Name) is null && root.FindAnnotation(TenantFilter.UnfilteredAnnotation) is null)
            {
                throw new InvalidOperationException(
                    $"{entity.ClrType.Name} is tenant-owned but has no tenant filter. Call modelBuilder.ApplyTenantFilters(this) at the end of OnModelCreating.");
            }
        }
    }
}

/// <summary>Fails when a foreign key could point at another tenant's row, so a forgotten ApplyTenantForeignKeys call can't go unnoticed.</summary>
internal sealed class TenantForeignKeyCheck : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context) =>
        TenantForeignKeys.Check(modelBuilder.Metadata);
}
