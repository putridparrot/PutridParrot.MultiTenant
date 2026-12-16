using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

/// <summary>
/// Stops the app from starting when it connects as a role that row-level security doesn't apply to: nothing else would
/// show that the policies are being skipped. Runs before any hosted service starts, the web server included.
/// </summary>
internal sealed class DatabaseRoleCheck<TContext>(IServiceScopeFactory scopes) : IHostedLifecycleService
    where TContext : DbContext, ITenantDbContext
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TContext>().Database;
        if (!database.IsRelational()) // an app's own tests may swap in the in-memory provider
            return;

        var bypassing = await database
            .SqlQuery<string>($"""SELECT rolname::text AS "Value" FROM pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)""")
            .ToListAsync(cancellationToken);

        if (bypassing is [var role])
        {
            throw new InvalidOperationException(
                $"{typeof(TContext).Name} connects to Postgres as '{role}', a superuser or BYPASSRLS role, so row-level security is skipped and doesn't separate tenants. " +
                "Connect as an ordinary role (NOSUPERUSER NOBYPASSRLS), and keep the other for migrations. To start anyway, use AddPostgreSqlIsolation(checkRole: false).");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
