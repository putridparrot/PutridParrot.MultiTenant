using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

/// <summary>
/// Stops the app from starting when row-level security isn't protecting it: nothing else would show that. Runs before
/// any hosted service starts, the web server included.
/// </summary>
internal sealed class IsolationCheck<TContext>(IServiceScopeFactory scopes, bool checkRole, bool checkTables, Type[] except) : IHostedLifecycleService
    where TContext : DbContext, ITenantDbContext
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        if (!context.Database.IsRelational()) // an app's own tests may swap in the in-memory provider
            return;

        if (checkRole)
            await CheckRoleAsync(context.Database, cancellationToken);
        if (checkTables)
            await CheckTablesAsync(context, cancellationToken);
    }

    private static async Task CheckRoleAsync(DatabaseFacade database, CancellationToken cancellationToken)
    {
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

    private async Task CheckTablesAsync(TContext context, CancellationToken cancellationToken)
    {
        var tables = context.Model.GetRelationalModel().Tables;
        if (except.FirstOrDefault(type => !tables.Any(table => Types(table).Any(entity => entity.ClrType == type))) is { } unknown)
            throw new ArgumentException($"{unknown.Name}, passed to AddPostgreSqlIsolation as except:, has no table in {typeof(TContext).Name}.");

        var names = tables
            .Where(table => Types(table).Any(HoldsTenantData) && !Types(table).Any(entity => except.Contains(entity.ClrType)))
            .Select(table => TenantIsolation.TableName(table.Name, table.Schema))
            .ToArray();

        // A table's owner skips its policies unless they are forced. Tables not created yet are left out by the join.
        var unprotected = await context.Database
            .SqlQuery<string>($"""
                SELECT t.name AS "Value"
                FROM unnest({names}) AS t(name)
                JOIN pg_class c ON c.oid = to_regclass(t.name)
                WHERE NOT (c.relrowsecurity AND (c.relforcerowsecurity OR NOT pg_has_role(c.relowner, 'USAGE')))
                ORDER BY t.name COLLATE "C"
                """)
            .ToListAsync(cancellationToken);

        if (unprotected.Count > 0)
        {
            throw new InvalidOperationException(
                $"These tables of {typeof(TContext).Name} hold tenants' rows, but row-level security doesn't protect them: {string.Join(", ", unprotected)}. " +
                "Call migrationBuilder.EnableTenantIsolation for each in a migration. One without a TenantId column, such as an owned collection's, must first become a tenant-owned entity. " +
                "To leave one unprotected, pass its entity to AddPostgreSqlIsolation as except:.");
        }
    }

    private static IEnumerable<IReadOnlyEntityType> Types(ITable table) => table.EntityTypeMappings.Select(mapping => mapping.TypeBase.ContainingEntityType);

    // Owned types count as their owner, as they may have a table of their own.
    private static bool HoldsTenantData(IReadOnlyEntityType entity)
    {
        while (entity.FindOwnership() is { } ownership)
            entity = ownership.PrincipalEntityType;
        return typeof(ITenantOwned).IsAssignableFrom(entity.ClrType);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
