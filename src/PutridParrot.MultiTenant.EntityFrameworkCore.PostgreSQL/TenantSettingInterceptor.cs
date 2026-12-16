using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

/// <summary>
/// Tells Postgres which tenant each command is for, for the row-level security policies to check. The tenant only ever
/// lasts for one transaction, so it can't be left on a connection, even one that a pooler shares between requests.
/// </summary>
/// <remarks>
/// Queries carry the tenant in front of them. Postgres runs the statements of one command as one transaction, so nothing
/// can come between. Saves can't do that, because the provider matches results to statements by position, so they always
/// run in a transaction, which is given the tenant as it starts.
/// </remarks>
internal sealed class TenantSettingInterceptor : IDbCommandInterceptor, IDbTransactionInterceptor, ISaveChangesInterceptor
{
    public static readonly TenantSettingInterceptor Instance = new();

    // ---------- Queries ----------

    public InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Prepare(command, eventData);
        return result;
    }

    public async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await PrepareAsync(command, eventData, cancellationToken);
        return result;
    }

    public InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Prepare(command, eventData);
        return result;
    }

    public async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await PrepareAsync(command, eventData, cancellationToken);
        return result;
    }

    public InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Prepare(command, eventData);
        return result;
    }

    public async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        await PrepareAsync(command, eventData, cancellationToken);
        return result;
    }

    private static void Prepare(DbCommand command, CommandEventData eventData)
    {
        if (AddTenant(command, eventData) is not { } tenant)
            return;
        using var setting = CreateCommand(command.Connection!, tenant, command.Transaction);
        setting.ExecuteNonQuery();
    }

    private static async Task PrepareAsync(DbCommand command, CommandEventData eventData, CancellationToken cancellationToken)
    {
        if (AddTenant(command, eventData) is { } tenant)
            await ApplyAsync(command.Connection!, tenant, command.Transaction, cancellationToken);
    }

    /// <summary>Puts the tenant in the command if it can. Otherwise returns it, to be sent first on its own.</summary>
    private static ITenantContext? AddTenant(DbCommand command, CommandEventData eventData)
    {
        // Migrations work on the schema, and some of their statements can't share a command with others.
        if (eventData.Context is not ITenantDbContext context || eventData.CommandSource == CommandSource.Migrations)
            return null;

        // EF Core's own transaction has the tenant already. Without one, this is inside a TransactionScope.
        if (eventData.CommandSource == CommandSource.SaveChanges)
            return eventData.Context.Database.CurrentTransaction is null ? context.CurrentTenant : null;

        if (command.CommandType != CommandType.Text)
            return context.CurrentTenant;

        command.CommandText = SettingSql(context.CurrentTenant) + command.CommandText;
        return null;
    }

    // ---------- Saves ----------

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        RequireTransaction(eventData.Context);
        return result;
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        RequireTransaction(eventData.Context);
        return new(result);
    }

    private static void RequireTransaction(DbContext? context)
    {
        if (context is ITenantDbContext)
            context.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
    }

    // ---------- Transactions ----------

    public DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result) =>
        Apply(connection, eventData, result);

    public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default) =>
        ApplyAsync(connection, eventData, result, cancellationToken);

    public DbTransaction TransactionUsed(DbConnection connection, TransactionEventData eventData, DbTransaction result) =>
        Apply(connection, eventData, result);

    public ValueTask<DbTransaction> TransactionUsedAsync(DbConnection connection, TransactionEventData eventData, DbTransaction result, CancellationToken cancellationToken = default) =>
        ApplyAsync(connection, eventData, result, cancellationToken);

    private static DbTransaction Apply(DbConnection connection, DbContextEventData eventData, DbTransaction transaction)
    {
        if (eventData.Context is ITenantDbContext context)
        {
            using var command = CreateCommand(connection, context.CurrentTenant, transaction);
            command.ExecuteNonQuery();
        }
        return transaction;
    }

    private static async ValueTask<DbTransaction> ApplyAsync(DbConnection connection, DbContextEventData eventData, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (eventData.Context is ITenantDbContext context)
            await ApplyAsync(connection, context.CurrentTenant, transaction, cancellationToken);
        return transaction;
    }

    // ---------- The setting ----------

    /// <summary>Sets the tenant for the rest of the current transaction. Outside one, it has no effect.</summary>
    public static async Task ApplyAsync(DbConnection connection, ITenantContext tenant, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, tenant, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DbCommand CreateCommand(DbConnection connection, ITenantContext tenant, DbTransaction? transaction)
    {
        var command = connection.CreateCommand();
        command.CommandText = SettingSql(tenant);
        command.Transaction = transaction;
        return command;
    }

    // Takes no parameters, which SET doesn't allow; a Guid can't hold anything harmful. RESET comes first because Postgres
    // logs a warning for SET LOCAL as the first statement, and it clears any value set outside this library.
    private static string SettingSql(ITenantContext tenant) =>
        $"RESET {TenantIsolation.TenantSetting}; SET LOCAL {TenantIsolation.TenantSetting} = '{tenant.TenantId}'; "
        + $"SET LOCAL {TenantIsolation.SystemSetting} = '{(tenant.IsSystem ? "on" : "")}';\n";
}
