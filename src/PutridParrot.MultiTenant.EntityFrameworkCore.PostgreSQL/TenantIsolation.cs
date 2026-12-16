using Microsoft.EntityFrameworkCore.Migrations;

namespace PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

/// <summary>How a table's rows are separated. By default a tenant can only see and change its own.</summary>
public sealed class TenantIsolationOptions
{
    /// <summary>The table's schema; null for the connection's default.</summary>
    public string? Schema { get; set; }

    /// <summary>The <c>uuid</c> column holding the owning tenant.</summary>
    public string TenantColumn { get; set; } = "TenantId";

    /// <summary>
    /// Lets <see cref="ITenantScopeFactory.RunAsSystemAsync"/> see and change every tenant's rows. Without it, the
    /// database shows system scopes nothing in this table.
    /// </summary>
    public bool AllowSystem { get; set; }

    /// <summary>Lets every connection read all rows, even with no tenant. Only for data that gives nothing away, such as a job list of ids and times.</summary>
    public bool ReadableByAll { get; set; }

    /// <summary>A second <c>uuid</c> column naming another tenant that may read and delete the row, but not add or change it.</summary>
    public string? SharedWithColumn { get; set; }
}

/// <summary>
/// Postgres row-level security for tenant tables. It applies to the table's owner too; only superusers and roles with
/// <c>BYPASSRLS</c> skip it, so the app must connect as neither.
/// </summary>
public static class TenantIsolation
{
    internal const string TenantSetting = "app.tenant_id";
    internal const string SystemSetting = "app.tenant_system";

    private static readonly string[] Commands = ["select", "insert", "update", "delete"];

    /// <summary>Turns on row-level security for a tenant table. Use it in the migration that creates the table.</summary>
    public static void EnableTenantIsolation(this MigrationBuilder migrationBuilder, string table, Action<TenantIsolationOptions>? configure = null)
    {
        var options = new TenantIsolationOptions();
        configure?.Invoke(options);
        migrationBuilder.Sql(EnableSql(table, options));
    }

    /// <summary>Undoes <see cref="EnableTenantIsolation"/>, for a migration's <c>Down</c>.</summary>
    public static void DisableTenantIsolation(this MigrationBuilder migrationBuilder, string table, string? schema = null) =>
        migrationBuilder.Sql(DisableSql(table, schema));

    /// <summary>The SQL that <see cref="EnableTenantIsolation"/> runs, for databases not managed by EF migrations.</summary>
    public static string EnableSql(string table, TenantIsolationOptions? options = null)
    {
        options ??= new();
        var name = TableName(table, options.Schema);

        // NULLIF: the setting is empty when there is no tenant, and then nothing matches.
        const string currentTenant = $"NULLIF(current_setting('{TenantSetting}', true), '')::uuid";
        var own = $"{Quote(options.TenantColumn)} = {currentTenant}";
        if (options.AllowSystem)
            own += $" OR current_setting('{SystemSetting}', true) = 'on'";

        var shared = options.SharedWithColumn is { } column ? $"{own} OR {Quote(column)} = {currentTenant}" : own;
        var readable = options.ReadableByAll ? "true" : shared;

        return $"""
            ALTER TABLE {name} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {name} FORCE ROW LEVEL SECURITY;
            CREATE POLICY tenant_select ON {name} FOR SELECT USING ({readable});
            CREATE POLICY tenant_insert ON {name} FOR INSERT WITH CHECK ({own});
            CREATE POLICY tenant_update ON {name} FOR UPDATE USING ({own}) WITH CHECK ({own});
            CREATE POLICY tenant_delete ON {name} FOR DELETE USING ({shared});
            """;
    }

    /// <summary>The SQL that <see cref="DisableTenantIsolation"/> runs.</summary>
    public static string DisableSql(string table, string? schema = null)
    {
        var name = TableName(table, schema);
        return string.Join('\n',
        [
            .. Commands.Select(command => $"DROP POLICY IF EXISTS tenant_{command} ON {name};"),
            $"ALTER TABLE {name} NO FORCE ROW LEVEL SECURITY;",
            $"ALTER TABLE {name} DISABLE ROW LEVEL SECURITY;"
        ]);
    }

    internal static string TableName(string table, string? schema) => schema is null ? Quote(table) : $"{Quote(schema)}.{Quote(table)}";

    private static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";
}
