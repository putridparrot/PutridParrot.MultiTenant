using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace PutridParrot.MultiTenant.EntityFrameworkCore;

/// <summary>Checks that changes about to be saved belong to the current tenant.</summary>
public static class TenantGuard
{
    /// <summary>
    /// Fills in <c>TenantId</c> on new entities that have none, and throws a <see cref="TenantException"/> for any
    /// change to another tenant's entity. Runs on every save by itself; call it only if your <c>SaveChanges</c>
    /// override reads <c>TenantId</c> (to write an audit trail, say), since that code runs before the automatic check.
    /// </summary>
    public static void EnforceTenant(this ChangeTracker changeTracker, ITenantContext tenant)
    {
        foreach (var entry in changeTracker.Entries<ITenantOwned>().ToList())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;

            var name = entry.Metadata.ClrType.Name;
            var tenantId = entry.Property(nameof(ITenantOwned.TenantId));

            if (tenant.IsSystem)
            {
                if (entry.Entity.TenantId == Guid.Empty)
                    throw new TenantException($"Can't save a {name} without a tenant. Work across tenants must set TenantId itself.");
                continue;
            }

            if (tenant.TenantId is not { } current)
                throw new TenantException($"Can't save a {name}: there is no current tenant.");

            if (entry.State == EntityState.Added && entry.Entity.TenantId == Guid.Empty)
                tenantId.CurrentValue = current;

            if (entry.Entity.TenantId != current || (entry.State != EntityState.Added && (Guid)tenantId.OriginalValue! != current))
                throw new TenantException($"Can't save a {name} that belongs to another tenant.");
        }
    }
}

/// <summary>Runs <see cref="TenantGuard"/> on every save. Holds no state: the tenant comes from the context being saved.</summary>
internal sealed class TenantGuardInterceptor : SaveChangesInterceptor
{
    public static readonly TenantGuardInterceptor Instance = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Enforce(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Enforce(eventData.Context);
        return new(result);
    }

    private static void Enforce(DbContext? context)
    {
        if (context is ITenantDbContext tenantContext)
            context.ChangeTracker.EnforceTenant(tenantContext.CurrentTenant);
    }
}
