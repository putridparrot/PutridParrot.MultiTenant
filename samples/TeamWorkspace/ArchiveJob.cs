using Microsoft.EntityFrameworkCore;
using PutridParrot.MultiTenant;
using PutridParrot.MultiTenant.EntityFrameworkCore;

namespace TeamWorkspace;

/// <summary>Archives projects nobody has touched for 90 days, in every workspace at once.</summary>
public sealed class ArchiveJob(ITenantScopeFactory scopes, ILogger<ArchiveJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Archiving failed; will retry"); }
        }
    }

    public Task RunOnceAsync(CancellationToken cancellationToken = default) =>
        scopes.RunAsSystemAsync("archive stale projects", async (services, ct) =>
        {
            var db = services.GetRequiredService<WorkspaceDbContext>();
            var cutoff = DateTimeOffset.UtcNow.AddDays(-90);
            await foreach (var project in db.Projects.AcrossTenants().Where(p => !p.Archived && p.LastActivity < cutoff).AsAsyncEnumerable().WithCancellation(ct))
                project.Archived = true;
            await db.SaveChangesAsync(ct);
        }, cancellationToken);
}
