using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using PutridParrot.MultiTenant;
using PutridParrot.MultiTenant.EntityFrameworkCore;

namespace TeamWorkspace;

/// <summary>The tenant.</summary>
public class Workspace
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Key { get; set; }
}

/// <summary>Who may use which workspace. Not tenant-owned: it is read to decide the tenant, before there is one.</summary>
public class Membership
{
    public Guid WorkspaceId { get; set; }
    public Workspace Workspace { get; set; } = null!;
    public required string UserId { get; set; }
}

public class Project : TenantEntity
{
    public required string Name { get; set; }
    public bool Archived { get; set; }
    public DateTimeOffset LastActivity { get; set; }
}

public class AuditRecord : TenantEntity
{
    public required string Action { get; set; }
    public required string EntityType { get; set; }
    public Guid EntityId { get; set; }
    public required string By { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

public class WorkspaceDbContext(DbContextOptions<WorkspaceDbContext> options, ITenantContext tenant, IHttpContextAccessor http)
    : IdentityDbContext<IdentityUser>(options), ITenantDbContext
{
    public ITenantContext CurrentTenant => tenant;

    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<AuditRecord> Audit => Set<AuditRecord>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<Workspace>().HasIndex(w => w.Key).IsUnique();
        b.Entity<Membership>().HasKey(m => new { m.UserId, m.WorkspaceId });
        b.Entity<Project>().HasIndex(p => new { p.TenantId, p.Name }).IsUnique();
        b.Entity<AuditRecord>().HasIndex(a => new { a.TenantId, a.At });
        b.ApplyTenantFilters(this);
        b.ApplyTenantForeignKeys();
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess) => throw new NotSupportedException("Use SaveChangesAsync.");

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        // The automatic check comes later, inside base.SaveChangesAsync. The audit records need the tenant now.
        ChangeTracker.EnforceTenant(CurrentTenant);

        var by = http.HttpContext?.User.Identity?.Name ?? "system";
        Audit.AddRange(ChangeTracker.Entries<Project>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(e => new AuditRecord
            {
                TenantId = e.Entity.TenantId,
                Action = e.State.ToString(),
                EntityType = nameof(Project),
                EntityId = e.Entity.Id,
                By = by
            })
            .ToList());

        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }
}
