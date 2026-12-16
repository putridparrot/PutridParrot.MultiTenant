using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

namespace PutridParrot.MultiTenant.Tests;

/// <summary>An app must not start as a role that skips row-level security.</summary>
public sealed class DatabaseRoleTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task An_ordinary_role_starts()
    {
        using var host = CreateHost("app");
        await host.StartAsync();
        Assert.True(host.Services.GetRequiredService<Job>().Started);
        await host.StopAsync();
    }

    [Theory, InlineData("SUPERUSER"), InlineData("BYPASSRLS")]
    public async Task A_role_that_skips_the_policies_stops_the_app_before_anything_runs(string attribute)
    {
        var role = await CreateRoleAsync($"stopped_{attribute.ToLowerInvariant()}", attribute);
        using var host = CreateHost(role);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Assert.Contains($"'{role}'", error.Message);
        Assert.False(host.Services.GetRequiredService<Job>().Started);
    }

    [Fact]
    public async Task The_check_can_be_turned_off()
    {
        using var host = CreateHost(await CreateRoleAsync("allowed", "BYPASSRLS"), checkRole: false);
        await host.StartAsync();
        Assert.True(host.Services.GetRequiredService<Job>().Started);
        await host.StopAsync();
    }

    private async Task<string> CreateRoleAsync(string name, string attribute)
    {
        await postgres.ExecuteAsOwnerAsync("postgres", $"CREATE ROLE {name} LOGIN PASSWORD 'app' {attribute}");
        return name;
    }

    private IHost CreateHost(string role, bool checkRole = true)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(postgres.ConnectionString(rls: true)) { Username = role }.ConnectionString;
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        // Registered first, so only the check's own timing can put it ahead of the job.
        builder.Services.AddSingleton<Job>();
        builder.Services.AddHostedService(services => services.GetRequiredService<Job>());
        builder.Services.AddDbContext<ShopDbContext>(o => o.UseNpgsql(connectionString));
        builder.Services.AddMultiTenant().AddPostgreSqlIsolation<ShopDbContext>(checkRole);
        return builder.Build();
    }

    private sealed class Job : IHostedService
    {
        public bool Started { get; private set; }
        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
