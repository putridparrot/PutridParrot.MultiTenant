using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

/// <summary>
/// Tells Postgres which tenant a connection works for each time EF Core opens it, for the row-level security policies
/// to check. Always sets both values, so nothing is left over from the connection's previous use.
/// </summary>
internal sealed class TenantConnectionInterceptor : DbConnectionInterceptor
{
    public static readonly TenantConnectionInterceptor Instance = new();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (eventData.Context is not ITenantDbContext context)
            return;
        using var command = CreateCommand(connection, context.CurrentTenant);
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is ITenantDbContext context)
            await ApplyAsync(connection, context.CurrentTenant, cancellationToken);
    }

    public static async Task ApplyAsync(DbConnection connection, ITenantContext tenant, CancellationToken cancellationToken, DbTransaction? transaction = null)
    {
        await using var command = CreateCommand(connection, tenant);
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DbCommand CreateCommand(DbConnection connection, ITenantContext tenant)
    {
        var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT set_config('{TenantIsolation.TenantSetting}', @tenant, false), set_config('{TenantIsolation.SystemSetting}', @system, false)";
        Add("tenant", tenant.TenantId?.ToString() ?? "");
        Add("system", tenant.IsSystem ? "on" : "");
        return command;

        void Add(string name, string value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }
}
