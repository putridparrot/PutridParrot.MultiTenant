using Microsoft.EntityFrameworkCore;
using PutridParrot.MultiTenant;

namespace PersonalSpace;

/// <summary>Writes due reminders into their owners' diaries: finds them across tenants, then handles each as its own tenant.</summary>
public sealed class ReminderJob(ITenantScopeFactory scopes, ILogger<ReminderJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Reminders failed; will retry"); }
        }
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var due = await scopes.RunAsSystemAsync("find due reminders", (services, ct) =>
            services.GetRequiredService<SpaceDbContext>().RemindersDue
                .Where(d => d.DueAt <= DateTimeOffset.UtcNow)
                .Select(d => new { d.ReminderId, d.TenantId })
                .ToListAsync(ct), cancellationToken);

        foreach (var item in due)
        {
            await scopes.RunAsync(item.TenantId, async (services, ct) =>
            {
                var db = services.GetRequiredService<SpaceDbContext>();
                var reminder = await db.Reminders.SingleAsync(r => r.Id == item.ReminderId, ct);
                db.Add(new DiaryEntry { Text = $"Reminder: {reminder.Text}" });
                db.Remove(reminder);
                await db.SaveChangesAsync(ct);
            }, cancellationToken);
        }
    }
}
