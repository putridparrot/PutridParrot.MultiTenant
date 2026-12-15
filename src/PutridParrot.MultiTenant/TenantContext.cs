namespace PutridParrot.MultiTenant;

/// <summary>Which tenant the current scope (a request, a job) is working for.</summary>
public interface ITenantContext
{
    /// <summary>The current tenant, or null when there is none.</summary>
    Guid? TenantId { get; }

    /// <summary>
    /// True inside <see cref="ITenantScopeFactory.RunAsSystemAsync"/>: work that deliberately spans tenants.
    /// Never true at the same time as a tenant is set.
    /// </summary>
    bool IsSystem { get; }

    /// <summary>
    /// Sets the tenant. It can be set once per scope: changing to a different tenant part-way through could mix
    /// two tenants' data, so that throws. To work for another tenant, use <see cref="ITenantScopeFactory"/>.
    /// </summary>
    void Set(Guid tenantId);
}

/// <summary>The default <see cref="ITenantContext"/>, registered per scope.</summary>
public sealed class TenantContext : ITenantContext
{
    /// <inheritdoc />
    public Guid? TenantId { get; private set; }

    /// <inheritdoc />
    public bool IsSystem { get; private set; }

    /// <inheritdoc />
    public void Set(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant id can't be empty.", nameof(tenantId));
        if (IsSystem)
            throw new TenantException("This is a system scope, which works across tenants. Use ITenantScopeFactory.RunAsync to work for one tenant.");
        if (TenantId is { } current && current != tenantId)
            throw new TenantException("The tenant has already been set for this scope. Use ITenantScopeFactory.RunAsync to work for another tenant.");

        TenantId = tenantId;
    }

    internal void EnterSystem()
    {
        if (TenantId is not null)
            throw new TenantException("A scope with a tenant can't become a system scope.");
        IsSystem = true;
    }
}

/// <summary>A tenancy rule was broken: no tenant where one is needed, or an attempt to cross from one tenant to another.</summary>
public sealed class TenantException(string message) : InvalidOperationException(message);
