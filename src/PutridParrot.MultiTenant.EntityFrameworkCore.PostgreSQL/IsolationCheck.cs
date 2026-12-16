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
        var model = context.Model.GetRelationalModel();
        var tables = model.Tables;
        if (except.FirstOrDefault(type => !tables.Concat<ITableBase>(model.Views).Any(table => Types(table).Any(entity => entity.ClrType == type))) is { } unknown)
            throw new ArgumentException($"{unknown.Name}, passed to AddPostgreSqlIsolation as except:, has no table or view in {typeof(TContext).Name}.");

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

        var exceptViews = model.Views
            .Where(view => Types(view).Any(entity => except.Contains(entity.ClrType)))
            .Select(view => TenantIsolation.TableName(view.Name, view.Schema))
            .ToArray();
        await CheckViewsAsync(context.Database, names, exceptViews, cancellationToken);
    }

    /// <summary>
    /// A view reads as its owner, or with security_invoker as the app, even beneath another view. This follows each view the app can
    /// use, through any views beneath it, to see which role reads the tenant tables, and whether their policies apply
    /// to that role. A materialized view is a copy of the rows, which can't have policies at all.
    /// </summary>
    private static async Task CheckViewsAsync(DatabaseFacade database, string[] tables, string[] except, CancellationToken cancellationToken)
    {
        var leaking = await database
            .SqlQuery<string>($"""
                WITH RECURSIVE
                app AS (SELECT oid FROM pg_roles WHERE rolname = current_user),
                views AS (
                    SELECT c.oid, c.relnamespace, c.relowner, c.relkind = 'm' AS stored,
                        COALESCE((SELECT option_value::boolean FROM pg_options_to_table(c.reloptions) WHERE option_name = 'security_invoker'), false) AS invoker
                    FROM pg_class c WHERE c.relkind IN ('v', 'm')),
                reads AS (
                    SELECT DISTINCT r.ev_class AS view, d.refobjid AS source
                    FROM pg_rewrite r
                    JOIN pg_depend d ON d.classid = 'pg_rewrite'::regclass AND d.objid = r.oid AND d.refclassid = 'pg_class'::regclass
                    WHERE r.ev_type = '1' AND d.refobjid <> r.ev_class),
                walk AS (
                    SELECT v.oid AS root, v.oid AS view, CASE WHEN v.invoker THEN app.oid ELSE v.relowner END AS role, v.stored
                    FROM views v CROSS JOIN app
                    WHERE has_schema_privilege(v.relnamespace, 'USAGE')
                        AND (has_any_column_privilege(v.oid, 'SELECT, INSERT, UPDATE') OR has_table_privilege(v.oid, 'DELETE'))
                        AND NOT EXISTS (SELECT 1 FROM unnest({except}) AS e(name) WHERE to_regclass(e.name) = v.oid)
                    UNION
                    SELECT w.root, v.oid, CASE WHEN v.invoker THEN app.oid ELSE v.relowner END, w.stored OR v.stored
                    FROM walk w CROSS JOIN app JOIN reads ON reads.view = w.view JOIN views v ON v.oid = reads.source)
                SELECT DISTINCT w.root::regclass::text COLLATE "C" AS "Value"
                FROM walk w
                CROSS JOIN app
                JOIN reads ON reads.view = w.view
                JOIN unnest({tables}) AS t(name) ON to_regclass(t.name) = reads.source
                JOIN pg_class c ON c.oid = reads.source
                JOIN pg_roles r ON r.oid = w.role
                WHERE w.stored OR (w.role <> app.oid AND (r.rolsuper OR r.rolbypassrls
                    OR (NOT c.relforcerowsecurity AND pg_has_role(w.role, c.relowner, 'USAGE'))))
                ORDER BY 1
                """)
            .ToListAsync(cancellationToken);

        if (leaking.Count > 0)
        {
            throw new InvalidOperationException(
                $"These views let the app past the row-level security of the tables they read: {string.Join(", ", leaking)}. " +
                "Create each WITH (security_invoker = true), or have an ordinary role own it. A materialized view can't be protected. " +
                "Otherwise revoke the app's access to it, or if showing every tenant's rows is intended, map an entity to it and pass that to AddPostgreSqlIsolation as except:.");
        }
    }

    private static IEnumerable<IReadOnlyEntityType> Types(ITableBase table) => table.EntityTypeMappings.Select(mapping => mapping.TypeBase.ContainingEntityType);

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
