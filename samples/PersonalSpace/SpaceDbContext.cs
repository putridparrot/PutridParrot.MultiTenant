using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using PutridParrot.MultiTenant;
using PutridParrot.MultiTenant.EntityFrameworkCore;

namespace PersonalSpace;

/// <summary>Each user is a tenant of one: their space.</summary>
public class User : IdentityUser
{
    public Guid SpaceId { get; set; } = Guid.CreateVersion7();
}

public class DiaryEntry : TenantEntity
{
    public required string Text { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Lets another space read this one's diary. Both sides can see the share.</summary>
public class DiaryShare : TenantEntity
{
    public Guid SharedWith { get; set; }
}

public class Reminder : TenantEntity
{
    public required string Text { get; set; }
}

/// <summary>When reminders are due. Holds only ids and times, so the job can look through everyone's without seeing anything private.</summary>
public class ReminderDue : ITenantOwned
{
    public Guid ReminderId { get; set; }
    public Guid TenantId { get; set; }
    public DateTimeOffset DueAt { get; set; }
}

public class SpaceDbContext(DbContextOptions<SpaceDbContext> options, ITenantContext tenant)
    : IdentityDbContext<User>(options), ITenantDbContext
{
    public ITenantContext CurrentTenant => tenant;

    public DbSet<DiaryEntry> Entries => Set<DiaryEntry>();
    public DbSet<DiaryShare> Shares => Set<DiaryShare>();
    public DbSet<Reminder> Reminders => Set<Reminder>();
    public DbSet<ReminderDue> RemindersDue => Set<ReminderDue>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<User>().HasIndex(u => u.SpaceId).IsUnique();
        b.Entity<DiaryEntry>().HasIndex(e => new { e.TenantId, e.CreatedAt });

        b.Entity<DiaryShare>().HasIndex(s => new { s.TenantId, s.SharedWith }).IsUnique();
        b.Entity<DiaryShare>().HasQueryFilter(TenantFilter.Name,
            s => s.TenantId == CurrentTenant.TenantId || s.SharedWith == CurrentTenant.TenantId);

        b.Entity<ReminderDue>(due =>
        {
            due.HasKey(d => d.ReminderId);
            due.HasIndex(d => d.DueAt);
            // The key includes the tenant, so a due time can't belong to a different space than its reminder.
            due.HasOne<Reminder>().WithOne()
                .HasForeignKey<ReminderDue>(d => new { d.ReminderId, d.TenantId })
                .HasPrincipalKey<Reminder>(r => new { r.Id, r.TenantId });
        });

        b.ApplyTenantFilters(this, except: typeof(ReminderDue));
    }
}
