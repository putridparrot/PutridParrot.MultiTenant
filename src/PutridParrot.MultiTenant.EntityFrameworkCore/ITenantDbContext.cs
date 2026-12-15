using Microsoft.EntityFrameworkCore;

namespace PutridParrot.MultiTenant.EntityFrameworkCore;

/// <summary>A <see cref="DbContext"/> that works for a tenant. Take <see cref="ITenantContext"/> in its constructor and return it here.</summary>
public interface ITenantDbContext
{
    /// <summary>The tenant this context works for. Read every time a query runs or changes are saved.</summary>
    ITenantContext CurrentTenant { get; }
}
