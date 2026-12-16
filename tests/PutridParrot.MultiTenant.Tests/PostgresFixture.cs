using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PutridParrot.MultiTenant.EntityFrameworkCore;
using PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Testcontainers.PostgreSql;

namespace PutridParrot.MultiTenant.Tests;

/// <summary>
/// A real Postgres with the same tables in two databases, one with row-level security. Tests connect as "app", an
/// ordinary role: the container's own user is a superuser, which row-level security doesn't apply to. Needs Docker.
/// </summary>
public class PostgresFixture : IAsyncLifetime
{
    private readonly INetwork _network = new NetworkBuilder().Build();
    private readonly PostgreSqlContainer _container;

    public PostgresFixture() =>
        _container = new PostgreSqlBuilder("postgres:18").WithNetwork(_network).WithNetworkAliases("db").Build();

    protected INetwork Network => _network;

    public virtual string ConnectionString(bool rls, int maxPoolSize = 20) => new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
    {
        Database = rls ? "rls" : "plain",
        Username = "app",
        Password = "app",
        MaxPoolSize = maxPoolSize
    }.ConnectionString;

    public virtual async Task InitializeAsync()
    {
        await _container.StartAsync();
        await ExecuteAsOwnerAsync("postgres", "CREATE ROLE app LOGIN PASSWORD 'app' NOSUPERUSER NOBYPASSRLS");

        foreach (var database in new[] { "plain", "rls" })
        {
            await ExecuteAsOwnerAsync("postgres", $"CREATE DATABASE {database}");
            var options = new DbContextOptionsBuilder<ShopDbContext>().UseNpgsql(OwnerConnectionString(database)).Options;
            await using var db = new ShopDbContext(options, new TenantContext());
            await db.Database.EnsureCreatedAsync();
            await ExecuteAsOwnerAsync(database, "GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO app");
        }

        await ExecuteAsOwnerAsync("rls", TenantIsolation.EnableSql("Orders", new() { AllowSystem = true }));
        await ExecuteAsOwnerAsync("rls", TenantIsolation.EnableSql("Lines"));
        await ExecuteAsOwnerAsync("rls", TenantIsolation.EnableSql("Attachments"));
        await ExecuteAsOwnerAsync("rls", TenantIsolation.EnableSql("Notes", new() { SharedWithColumn = nameof(SharedNote.SharedWith) }));
        await ExecuteAsOwnerAsync("rls", TenantIsolation.EnableSql("Jobs", new() { ReadableByAll = true }));
    }

    public virtual async Task DisposeAsync()
    {
        await _container.DisposeAsync();
        await _network.DisposeAsync();
    }

    /// <summary>An application's services, set up as the README says.</summary>
    public ServiceProvider CreateServices(bool rls, int maxPoolSize = 20)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ShopDbContext>(o => o.UseNpgsql(ConnectionString(rls, maxPoolSize)));
        var multiTenant = services.AddMultiTenant();
        if (rls)
            multiTenant.AddPostgreSqlIsolation<ShopDbContext>();
        else
            multiTenant.AddEntityFrameworkCore<ShopDbContext>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    public async Task ExecuteAsOwnerAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(OwnerConnectionString(database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsOwnerAsync<T>(bool rls, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(OwnerConnectionString(rls ? "rls" : "plain"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    public static async Task<long> CountAsync(string connectionString, string table)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public string OwnerConnectionString(string database) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = database }.ConnectionString;
}

/// <summary>The same, but the app connects through PgBouncer, which shares two connections between all its requests.</summary>
public sealed class PooledPostgresFixture : PostgresFixture
{
    private IContainer _pooler = null!;

    public override string ConnectionString(bool rls, int maxPoolSize = 20) => new NpgsqlConnectionStringBuilder(base.ConnectionString(rls, maxPoolSize))
    {
        Host = _pooler.Hostname,
        Port = _pooler.GetMappedPublicPort(5432)
    }.ConnectionString;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _pooler = new ContainerBuilder("edoburu/pgbouncer:v1.24.1-p1")
            .WithNetwork(Network)
            .WithEnvironment("DB_HOST", "db")
            .WithEnvironment("DB_USER", "app")
            .WithEnvironment("DB_PASSWORD", "app")
            .WithEnvironment("AUTH_TYPE", "scram-sha-256")
            .WithEnvironment("POOL_MODE", "transaction")
            .WithEnvironment("DEFAULT_POOL_SIZE", "2")
            .WithPortBinding(5432, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("process up"))
            .Build();
        await _pooler.StartAsync();
    }

    public override async Task DisposeAsync()
    {
        await _pooler.DisposeAsync();
        await base.DisposeAsync();
    }
}
