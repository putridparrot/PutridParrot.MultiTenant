using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using PutridParrot.MultiTenant.EntityFrameworkCore;
using PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

namespace PutridParrot.MultiTenant.Tests;

/// <summary>
/// An app must not start while it can use a view that gets past row-level security. Each test also queries the views
/// as the app, with no tenant, so the check is held to what Postgres really does.
/// </summary>
public sealed class ViewPolicyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private readonly string _database = $"views_{Guid.NewGuid():N}";
    private readonly string _ordinary = $"ordinary_{Guid.NewGuid():N}";

    private string AppConnectionString =>
        new NpgsqlConnectionStringBuilder(postgres.ConnectionString(rls: true)) { Database = _database }.ConnectionString;

    public async Task InitializeAsync()
    {
        await postgres.ExecuteAsOwnerAsync("postgres", $"CREATE DATABASE {_database}");
        await using var db = new LedgerDbContext(
            new DbContextOptionsBuilder<LedgerDbContext>().UseNpgsql(postgres.OwnerConnectionString(_database)).Options, new TenantContext());
        await db.Database.EnsureCreatedAsync();
        await ExecuteAsync($"""
            {TenantIsolation.EnableSql("Payments")}
            INSERT INTO "Payments" ("Id", "TenantId") VALUES (gen_random_uuid(), gen_random_uuid());
            CREATE ROLE {_ordinary};
            GRANT SELECT ON "Payments" TO app, {_ordinary};
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_superusers_view_leaks_and_stops_the_app()
    {
        await CreateViewAsync("v");
        await LeaksAsync("v");
    }

    [Fact]
    public async Task A_view_that_reads_as_the_app_is_safe()
    {
        await CreateViewAsync("v", options: "WITH (security_invoker = true)");
        await CreateViewAsync("w", options: "WITH (security_invoker = on)");
        await SafeAsync("v", "w");
    }

    [Fact]
    public async Task An_ordinary_roles_view_is_safe()
    {
        await CreateViewAsync("v", owner: _ordinary);
        await SafeAsync("v");
    }

    [Fact]
    public async Task The_table_owners_view_leaks_if_policies_are_not_forced()
    {
        await CreateViewAsync("v", owner: _ordinary);
        await ExecuteAsync($"ALTER TABLE \"Payments\" OWNER TO {_ordinary}");
        await SafeAsync("v");
        await ExecuteAsync("ALTER TABLE \"Payments\" NO FORCE ROW LEVEL SECURITY");
        await LeaksAsync("v");
    }

    [Fact]
    public async Task A_safe_looking_view_over_a_leaking_one_leaks()
    {
        await CreateViewAsync("hidden", grant: false);
        await ExecuteAsync($"GRANT SELECT ON hidden TO {_ordinary}");
        await CreateViewAsync("v", from: "hidden", owner: _ordinary);
        await LeaksAsync("v"); // and not the hidden one, which the app can't use itself
    }

    [Fact]
    public async Task A_view_that_reads_as_the_app_is_safe_even_under_a_superusers_view()
    {
        await CreateViewAsync("inner_view", options: "WITH (security_invoker = true)");
        await CreateViewAsync("v", from: "inner_view");
        await SafeAsync("v");
    }

    [Fact]
    public async Task A_materialized_view_leaks()
    {
        await ExecuteAsync("CREATE MATERIALIZED VIEW v AS SELECT * FROM \"Payments\"; GRANT SELECT ON v TO app");
        await LeaksAsync("v");
    }

    [Fact]
    public async Task Views_the_app_cannot_use_or_of_other_tables_are_ignored()
    {
        await CreateViewAsync("v", grant: false);
        await CreateViewAsync("w", from: "pg_class");
        await StartsAsync();
    }

    [Fact]
    public async Task A_view_that_can_only_be_written_to_counts()
    {
        await CreateViewAsync("v", grant: false);
        await ExecuteAsync("GRANT DELETE ON v TO app");
        Assert.Contains(": v.", await FailsAsync());
    }

    [Fact]
    public async Task An_excepted_view_starts()
    {
        await CreateViewAsync("\"AllPayments\"");
        await LeaksAsync("\"AllPayments\"");
        await StartsAsync(typeof(AnyPayment));
    }

    // ---------- Helpers ----------

    private Task ExecuteAsync(string sql) => postgres.ExecuteAsOwnerAsync(_database, sql);

    private Task CreateViewAsync(string name, string from = "\"Payments\"", string options = "", string? owner = null, bool grant = true) =>
        ExecuteAsync($"CREATE VIEW {name} {options} AS SELECT * FROM {from};"
            + (owner is null ? "" : $"ALTER VIEW {name} OWNER TO {owner};")
            + (grant ? $"GRANT SELECT ON {name} TO app;" : ""));

    private async Task LeaksAsync(string view)
    {
        Assert.Equal(1, await PostgresFixture.CountAsync(AppConnectionString, view));
        Assert.Contains($": {view}.", await FailsAsync());
    }

    private async Task SafeAsync(params string[] views)
    {
        foreach (var view in views)
            Assert.Equal(0, await PostgresFixture.CountAsync(AppConnectionString, view));
        await StartsAsync();
    }

    private async Task<string> FailsAsync()
    {
        using var host = CreateHost();
        return (await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync())).Message;
    }

    private async Task StartsAsync(params Type[] except)
    {
        using var host = CreateHost(except);
        await host.StartAsync();
        await host.StopAsync();
    }

    private IHost CreateHost(params Type[] except)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddDbContext<LedgerDbContext>(o => o.UseNpgsql(AppConnectionString));
        builder.Services.AddMultiTenant().AddPostgreSqlIsolation<LedgerDbContext>(except: except);
        return builder.Build();
    }

    private class Payment : TenantEntity;

    private class AnyPayment
    {
        public Guid Id { get; set; }
    }

    private class LedgerDbContext(DbContextOptions<LedgerDbContext> options, ITenantContext tenant) : DbContext(options), ITenantDbContext
    {
        public ITenantContext CurrentTenant => tenant;

        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<Payment>().ToTable("Payments");
            b.Entity<AnyPayment>().HasNoKey().ToView("AllPayments");
            b.ApplyTenantFilters(this);
        }
    }
}
