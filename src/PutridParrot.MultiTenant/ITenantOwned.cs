namespace PutridParrot.MultiTenant;

/// <summary>Something that belongs to exactly one tenant.</summary>
public interface ITenantOwned
{
    /// <summary>The owning tenant. Leave it empty on new entities: it is filled in from the current tenant on save.</summary>
    Guid TenantId { get; set; }
}

/// <summary>Optional base class for tenant-owned entities. Implementing <see cref="ITenantOwned"/> directly works just as well.</summary>
public abstract class TenantEntity : ITenantOwned
{
    /// <summary>The entity's key. Generated on save when left empty.</summary>
    public Guid Id { get; set; }

    /// <inheritdoc />
    public Guid TenantId { get; set; }
}
