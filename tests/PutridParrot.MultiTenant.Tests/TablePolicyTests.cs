using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using PutridParrot.MultiTenant.EntityFrameworkCore;
using PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

namespace PutridParrot.MultiTenant.Tests;

/// <summary>An app must not start while a table that holds tenants' rows has no row-level security.</summary>
public sealed class TablePolicyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private readonly string _database = $"policies_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await postgres.ExecuteAsOwnerAsync("postgres", $"CREATE DATABASE {_database}");
        await using var db = new BillingDbContext(
            new DbContextOptionsBuilder<BillingDbContext>().UseNpgsql(postgres.OwnerConnectionString(_database)).Options, new TenantContext());
        await db.Database.EnsureCreatedAsync();
        await ExecuteAsync("GRANT USAGE ON SCHEMA billing TO app");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Every_unprotected_table_is_named()
    {
        var message = await FailsAsync();
        Assert.Contains("\"Payments\", \"billing\".\"InvoiceItem\", \"billing\".\"Invoices\".", message);
        Assert.DoesNotContain("Currencies", message); // not tenants' data
    }

    [Fact]
    public async Task Protected_and_excepted_tables_start()
    {
        await ProtectAsync("Payments");
        await ProtectAsync("Invoices", "billing");
        Assert.Contains(": \"billing\".\"InvoiceItem\".", await FailsAsync()); // an owned collection's table counts too
        await StartsAsync(except: typeof(InvoiceItem));
    }

    [Fact]
    public async Task The_check_can_be_turned_off() => await StartsAsync(checkTables: false);

    [Fact]
    public async Task Tables_not_created_yet_are_skipped()
    {
        await ExecuteAsync("DROP TABLE \"Payments\"; DROP SCHEMA billing CASCADE");
        await StartsAsync();
    }

    [Fact]
    public async Task An_owner_that_its_policies_do_not_apply_to_fails()
    {
        await ProtectAsync("Payments");
        await ExecuteAsync("ALTER TABLE \"Payments\" NO FORCE ROW LEVEL SECURITY");
        await StartsAsync(except: [typeof(Invoice), typeof(InvoiceItem)]); // someone else owns it

        await ExecuteAsync("ALTER TABLE \"Payments\" OWNER TO app");
        Assert.Contains(": \"Payments\".", await FailsAsync(typeof(Invoice), typeof(InvoiceItem)));
    }

    [Fact]
    public async Task An_unknown_exception_fails()
    {
        using var host = CreateHost(true, [typeof(Order)]);
        Assert.Contains("Order", (await Assert.ThrowsAsync<ArgumentException>(() => host.StartAsync())).Message);
    }

    // ---------- Helpers ----------

    private Task ExecuteAsync(string sql) => postgres.ExecuteAsOwnerAsync(_database, sql);

    private Task ProtectAsync(string table, string? schema = null) => ExecuteAsync(TenantIsolation.EnableSql(table, new() { Schema = schema }));

    private async Task<string> FailsAsync(params Type[] except)
    {
        using var host = CreateHost(true, except);
        return (await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync())).Message;
    }

    private async Task StartsAsync(bool checkTables = true, params Type[] except)
    {
        using var host = CreateHost(checkTables, except);
        await host.StartAsync();
        await host.StopAsync();
    }

    private IHost CreateHost(bool checkTables, Type[] except)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(postgres.ConnectionString(rls: true)) { Database = _database }.ConnectionString;
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddDbContext<BillingDbContext>(o => o.UseNpgsql(connectionString));
        builder.Services.AddMultiTenant().AddPostgreSqlIsolation<BillingDbContext>(checkTables: checkTables, except: except);
        return builder.Build();
    }

    private class Payment : TenantEntity;

    private class Invoice : TenantEntity
    {
        public List<InvoiceItem> Items { get; set; } = [];
    }

    private class InvoiceItem
    {
        public required string Text { get; set; }
    }

    private class Currency
    {
        public Guid Id { get; set; }
    }

    private class BillingDbContext(DbContextOptions<BillingDbContext> options, ITenantContext tenant) : DbContext(options), ITenantDbContext
    {
        public ITenantContext CurrentTenant => tenant;

        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<Payment>().ToTable("Payments");
            b.Entity<Invoice>().ToTable("Invoices", "billing").OwnsMany(i => i.Items, items => items.ToTable("InvoiceItem", "billing"));
            b.Entity<Currency>().ToTable("Currencies");
            b.ApplyTenantFilters(this);
            b.ApplyTenantForeignKeys();
        }
    }
}
