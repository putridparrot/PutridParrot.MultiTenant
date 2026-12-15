using Microsoft.EntityFrameworkCore;
using PutridParrot.MultiTenant.EntityFrameworkCore;

namespace PutridParrot.MultiTenant.Tests;

public class Order : TenantEntity
{
    public required string Name { get; set; }
    public List<OrderLine> Lines { get; set; } = [];
    public List<Attachment> Attachments { get; set; } = [];
}

public class OrderLine : TenantEntity
{
    public Guid OrderId { get; set; }
    public required string Text { get; set; }
}

/// <summary>Has an ordinary foreign key, without the tenant: nothing stops it pointing at another tenant's order.</summary>
public class Attachment : TenantEntity
{
    public Guid OrderId { get; set; }
}

/// <summary>Seen by its owner and by one other tenant.</summary>
public class SharedNote : TenantEntity
{
    public Guid SharedWith { get; set; }
    public required string Text { get; set; }
}

/// <summary>Every tenant may read these.</summary>
public class JobDue : TenantEntity
{
    public DateTimeOffset DueAt { get; set; }
}

public class ShopDbContext(DbContextOptions<ShopDbContext> options, ITenantContext tenant) : DbContext(options), ITenantDbContext
{
    public ITenantContext CurrentTenant => tenant;

    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderLine> Lines => Set<OrderLine>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<SharedNote> Notes => Set<SharedNote>();
    public DbSet<JobDue> Jobs => Set<JobDue>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        // The line's foreign key includes the tenant, so a line can't point at another tenant's order.
        b.Entity<Order>().HasMany(o => o.Lines).WithOne()
            .HasForeignKey(l => new { l.OrderId, l.TenantId })
            .HasPrincipalKey(o => new { o.Id, o.TenantId });

        b.Entity<SharedNote>().HasQueryFilter(TenantFilter.Name,
            n => n.TenantId == CurrentTenant.TenantId || n.SharedWith == CurrentTenant.TenantId);

        b.ApplyTenantFilters(this, except: typeof(JobDue));
    }
}
