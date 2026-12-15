using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace PutridParrot.MultiTenant.EntityFrameworkCore;

/// <summary>The query filter that keeps each tenant to its own rows.</summary>
public static class TenantFilter
{
    /// <summary>
    /// The filter's name. To give an entity a tenant filter of its own (a row two tenants share, say), declare one
    /// with this name before calling <see cref="ApplyTenantFilters"/>, which then leaves it alone.
    /// </summary>
    public const string Name = "Tenant";

    internal const string UnfilteredAnnotation = "PutridParrot.MultiTenant:Unfiltered";

    /// <summary>
    /// Gives every <see cref="ITenantOwned"/> entity a filter to the current tenant; with no tenant, queries return
    /// nothing. Also makes <c>TenantId</c> a concurrency token, so an update or delete only touches a row that really
    /// is the tenant's. Call it at the end of <c>OnModelCreating</c>.
    /// </summary>
    /// <param name="modelBuilder">The model builder.</param>
    /// <param name="context">The context being configured: pass <c>this</c>.</param>
    /// <param name="except">Tenant-owned entities whose rows every tenant may read. Writes to them are still guarded.</param>
    public static void ApplyTenantFilters<TContext>(this ModelBuilder modelBuilder, TContext context, params Type[] except)
        where TContext : DbContext, ITenantDbContext
    {
        var owned = modelBuilder.Model.GetEntityTypes()
            .Where(type => typeof(ITenantOwned).IsAssignableFrom(type.ClrType) && !type.IsOwned())
            .ToList();

        if (except.FirstOrDefault(type => owned.All(entity => entity.ClrType != type)) is { } unknown)
            throw new ArgumentException($"{unknown.Name} isn't a tenant-owned entity in this model.", nameof(except));

        foreach (var entity in owned)
        {
            var root = entity.GetRootType();
            if (!typeof(ITenantOwned).IsAssignableFrom(root.ClrType))
            {
                throw new InvalidOperationException(
                    $"{entity.ClrType.Name} is tenant-owned but its base entity {root.ClrType.Name} isn't. EF Core only filters the root of a hierarchy, so implement ITenantOwned there.");
            }

            if (entity != root)
                continue;

            var tenantId = entity.FindProperty(nameof(ITenantOwned.TenantId))
                ?? throw new InvalidOperationException($"{entity.ClrType.Name}.TenantId must be mapped to a column.");
            if (!tenantId.IsPrimaryKey())
                tenantId.IsConcurrencyToken = true;

            if (except.Contains(entity.ClrType))
                entity.SetAnnotation(UnfilteredAnnotation, true);
            else if (entity.FindDeclaredQueryFilter(Name) is null)
                modelBuilder.Entity(entity.ClrType).HasQueryFilter(Name, OwnRowsOnly(entity.ClrType, context));
        }
    }

    /// <summary>
    /// The entities of every tenant. Only allowed inside <see cref="ITenantScopeFactory.RunAsSystemAsync"/>.
    /// Other query filters, such as soft delete, still apply.
    /// </summary>
    public static IQueryable<TEntity> AcrossTenants<TEntity>(this DbSet<TEntity> set)
        where TEntity : class, ITenantOwned
    {
        var context = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions
            .GetService<Microsoft.EntityFrameworkCore.Infrastructure.ICurrentDbContext>(set).Context;
        return context is ITenantDbContext { CurrentTenant.IsSystem: true }
            ? set.IgnoreQueryFilters([Name])
            : throw new TenantException($"Reading {typeof(TEntity).Name} across tenants is only allowed inside ITenantScopeFactory.RunAsSystemAsync.");
    }

    // row => (Guid?)row.TenantId == context.CurrentTenant.TenantId
    // EF Core swaps the context constant for whichever context runs the query, so it's read afresh each time.
    private static LambdaExpression OwnRowsOnly(Type entityType, ITenantDbContext context)
    {
        var row = Expression.Parameter(entityType, "row");
        var rowTenant = Expression.Property(row, nameof(ITenantOwned.TenantId));
        var currentTenant = Expression.Property(
            Expression.Property(Expression.Constant(context, typeof(ITenantDbContext)), nameof(ITenantDbContext.CurrentTenant)),
            nameof(ITenantContext.TenantId));
        return Expression.Lambda(Expression.Equal(Expression.Convert(rowTenant, typeof(Guid?)), currentTenant), row);
    }
}
