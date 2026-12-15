using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PersonalSpace;
using TeamWorkspace;
using Testcontainers.PostgreSql;

namespace PutridParrot.MultiTenant.Samples.Tests;

/// <summary>Both samples, run whole against a real Postgres set up as samples/compose.yaml does. Needs Docker.</summary>
public sealed class SamplesFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18").Build();

    public WebApplicationFactory<SpaceDbContext> PersonalSpace { get; private set; } = null!;
    public WebApplicationFactory<WorkspaceDbContext> TeamWorkspace { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        await using (var connection = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "app-role.sql")), connection);
            await command.ExecuteNonQueryAsync();
        }

        PersonalSpace = Start<SpaceDbContext>("personalspace");
        TeamWorkspace = Start<WorkspaceDbContext>("teamworkspace");
    }

    public async Task DisposeAsync()
    {
        await PersonalSpace.DisposeAsync();
        await TeamWorkspace.DisposeAsync();
        await _container.DisposeAsync();
    }

    private WebApplicationFactory<T> Start<T>(string database) where T : class
    {
        var owner = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = database };
        var app = new NpgsqlConnectionStringBuilder(owner.ConnectionString) { Username = "app", Password = "app" };
        return new WebApplicationFactory<T>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:Owner", owner.ConnectionString);
            host.UseSetting("ConnectionStrings:App", app.ConnectionString);
        });
    }
}

public sealed class SampleTests(SamplesFixture samples) : IClassFixture<SamplesFixture>
{
    private const string Password = "Passw0rd!";

    // ---------- PersonalSpace ----------

    [Fact]
    public async Task Each_person_sees_only_their_own_diary()
    {
        var (ann, _) = await SignUpAsync();
        var (bob, _) = await SignUpAsync();
        await PostAsync(ann, "/entries", new { text = "Ann's secret" });

        Assert.Equal(["Welcome", "Ann's secret"], await ListAsync(ann, "/entries"));
        Assert.Equal(["Welcome"], await ListAsync(bob, "/entries"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await samples.PersonalSpace.CreateClient().GetAsync("/entries")).StatusCode);
    }

    [Fact]
    public async Task A_shared_diary_can_be_read_only_by_whom_it_was_shared_with()
    {
        var (ann, annSpace) = await SignUpAsync();
        var (bob, bobSpace) = await SignUpAsync();
        var (eve, _) = await SignUpAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/shared/{annSpace}/entries")).StatusCode);

        await PostAsync(ann, $"/shares/{bobSpace}", new { });
        Assert.Equal(["Welcome"], await ListAsync(bob, $"/shared/{annSpace}/entries"));
        Assert.Equal(HttpStatusCode.NotFound, (await eve.GetAsync($"/shared/{annSpace}/entries")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync($"/shared/{bobSpace}/entries")).StatusCode); // one way only
    }

    [Fact]
    public async Task Due_reminders_reach_their_own_diary()
    {
        var (ann, _) = await SignUpAsync();
        var (bob, _) = await SignUpAsync();
        await PostAsync(ann, "/reminders", new { text = "call mum", dueAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
        await PostAsync(bob, "/reminders", new { text = "not yet", dueAt = DateTimeOffset.UtcNow.AddDays(1) });

        var job = samples.PersonalSpace.Services.GetRequiredService<ReminderJob>();
        await job.RunOnceAsync();
        await job.RunOnceAsync(); // handled once, not twice

        Assert.Equal(["Welcome", "Reminder: call mum"], await ListAsync(ann, "/entries"));
        Assert.Equal(["Welcome"], await ListAsync(bob, "/entries"));
    }

    // ---------- TeamWorkspace ----------

    [Fact]
    public async Task Only_members_can_use_a_workspace()
    {
        var (ann, acme) = await WithWorkspaceAsync();
        var (bob, globex) = await WithWorkspaceAsync();
        await PostAsync(ann, $"/w/{acme}/projects", new { name = "Rocket" });

        Assert.Equal(["Rocket"], await ListAsync(ann, $"/w/{acme}/projects"));
        Assert.Empty(await ListAsync(bob, $"/w/{globex}/projects"));
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.GetAsync($"/w/{acme}/projects")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync($"/w/{acme}/projects", new { name = "planted" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.GetAsync("/w/no-such-workspace/projects")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await samples.TeamWorkspace.CreateClient().GetAsync($"/w/{acme}/projects")).StatusCode);
    }

    [Fact]
    public async Task A_job_across_workspaces_audits_each_change_in_its_own()
    {
        var (ann, acme) = await WithWorkspaceAsync();
        var (bob, globex) = await WithWorkspaceAsync();
        var longAgo = DateTimeOffset.UtcNow.AddDays(-100);
        await PostAsync(ann, $"/w/{acme}/projects", new { name = "Old", lastActivity = longAgo });
        await PostAsync(ann, $"/w/{acme}/projects", new { name = "Current" });
        await PostAsync(bob, $"/w/{globex}/projects", new { name = "Old", lastActivity = longAgo });

        await samples.TeamWorkspace.Services.GetRequiredService<ArchiveJob>().RunOnceAsync();

        Assert.Equal(["Current"], await ListAsync(ann, $"/w/{acme}/projects"));
        Assert.Empty(await ListAsync(bob, $"/w/{globex}/projects"));

        var audit = await ListAsync(ann, $"/w/{acme}/audit");
        Assert.Equal(3, audit.Count);
        Assert.Equal("system Modified Project", audit[^1]);
        Assert.Equal(2, (await ListAsync(bob, $"/w/{globex}/audit")).Count);
    }

    // ---------- Both ----------

    // Guards against a tenant table added without its policies, and against connecting as a role that skips them.
    [Theory]
    [InlineData("personalspace", new[] { "Entries", "Reminders", "RemindersDue", "Shares" })]
    [InlineData("teamworkspace", new[] { "Audit", "Projects" })]
    public async Task Every_tenant_table_has_row_level_security(string database, string[] expected)
    {
        _ = samples.PersonalSpace.Services; // starts the app, which migrates
        _ = samples.TeamWorkspace.Services;

        var services = database == "personalspace" ? samples.PersonalSpace.Services : samples.TeamWorkspace.Services;
        var connectionString = services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["ConnectionStrings:App"];
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await using var role = new NpgsqlCommand("SELECT rolsuper OR rolbypassrls FROM pg_roles WHERE rolname = current_user", connection);
        Assert.False((bool)(await role.ExecuteScalarAsync())!);

        await using var tables = new NpgsqlCommand(
            """
            SELECT array_agg(c.relname::text ORDER BY c.relname) FROM pg_class c
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'TenantId'
            WHERE c.relkind = 'r' AND c.relrowsecurity AND c.relforcerowsecurity
            """, connection);
        Assert.Equal(expected, (string[])(await tables.ExecuteScalarAsync())!);

        await using var unprotected = new NpgsqlCommand(
            """
            SELECT count(*) FROM pg_class c
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'TenantId'
            WHERE c.relkind = 'r' AND NOT (c.relrowsecurity AND c.relforcerowsecurity)
            """, connection);
        Assert.Equal(0L, await unprotected.ExecuteScalarAsync());
    }

    // ---------- Helpers ----------

    private async Task<(HttpClient Client, Guid SpaceId)> SignUpAsync()
    {
        var client = samples.PersonalSpace.CreateClient();
        var email = NewEmail();
        var response = await PostAsync(client, "/signup", new { email, password = Password });
        var spaceId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("spaceId").GetGuid();
        await SignInAsync(client, email);
        return (client, spaceId);
    }

    private async Task<(HttpClient Client, string Workspace)> WithWorkspaceAsync()
    {
        var client = samples.TeamWorkspace.CreateClient();
        var email = NewEmail();
        await PostAsync(client, "/account/register", new { email, password = Password });
        await SignInAsync(client, email);
        var key = "w" + Guid.NewGuid().ToString("N");
        await PostAsync(client, "/workspaces", new { key });
        return (client, key);
    }

    private static async Task SignInAsync(HttpClient client, string email)
    {
        var response = await PostAsync(client, "/account/login", new { email, password = Password });
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body)
    {
        var response = await client.PostAsJsonAsync(path, body);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return response;
    }

    private static async Task<List<string>> ListAsync(HttpClient client, string path) => (await client.GetFromJsonAsync<List<string>>(path))!;

    private static string NewEmail() => $"{Guid.NewGuid():N}@example.com";
}
