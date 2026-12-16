using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

/// <summary>Connects Entity Framework Core contexts to Postgres row-level security.</summary>
public static class MultiTenantPostgreSqlExtensions
{
    /// <summary>
    /// As <c>AddEntityFrameworkCore</c>, and also passes the tenant to Postgres for the policies made by
    /// <see cref="TenantIsolation.EnableTenantIsolation"/>.
    /// </summary>
    /// <remarks>
    /// The tenant is a session setting, so this needs session-mode connections: Npgsql's own pool is fine. A
    /// transaction-mode pooler (PgBouncer in that mode, Neon's "-pooler" endpoint) or Npgsql multiplexing is not, since
    /// a statement could run on a connection set up for someone else's request.
    /// </remarks>
    /// <param name="builder">The builder.</param>
    /// <param name="checkRole">
    /// Connects when the app's host starts, and stops it if the role is a superuser or has <c>BYPASSRLS</c>, as Postgres
    /// then skips every policy. The app also won't start if the database can't be reached.
    /// </param>
    /// <param name="checkTables">
    /// Does the same if a table that holds tenants' rows isn't protected by row-level security, or a view the app can
    /// use gets past it. Tables that don't exist yet are skipped.
    /// </param>
    /// <param name="except">Entities whose tables or views are meant to have no row-level security.</param>
    public static MultiTenantBuilder AddPostgreSqlIsolation<TContext>(this MultiTenantBuilder builder, bool checkRole = true, bool checkTables = true, params Type[] except)
        where TContext : DbContext, ITenantDbContext
    {
        builder.AddEntityFrameworkCore<TContext>();
        builder.Services.ConfigureDbContext<TContext>(options => options.UsePostgreSqlIsolation());
        if (checkRole || checkTables)
        {
            builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, IsolationCheck<TContext>>(services =>
                new(services.GetRequiredService<IServiceScopeFactory>(), checkRole, checkTables, except)));
        }
        return builder;
    }

    /// <summary>The same for a context created by hand, as tests and design-time factories do.</summary>
    public static DbContextOptionsBuilder UsePostgreSqlIsolation(this DbContextOptionsBuilder options) =>
        options.UseMultiTenant().AddInterceptors(TenantConnectionInterceptor.Instance);

    /// <summary>
    /// Sets the tenant part-way through, including on a connection that is already open. For when the tenant is only
    /// known once a transaction has started, such as while creating it. <c>ITenantContext.Set</c> alone doesn't reach
    /// an open connection, which would go on seeing nothing.
    /// </summary>
    public static async Task UseTenantAsync<TContext>(this TContext context, Guid tenantId, CancellationToken cancellationToken = default)
        where TContext : DbContext, ITenantDbContext
    {
        context.CurrentTenant.Set(tenantId);
        var connection = context.Database.GetDbConnection();
        if (connection.State == ConnectionState.Open)
            await TenantConnectionInterceptor.ApplyAsync(connection, context.CurrentTenant, cancellationToken, context.Database.CurrentTransaction?.GetDbTransaction());
    }
}
