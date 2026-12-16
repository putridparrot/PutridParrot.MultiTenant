using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PutridParrot.MultiTenant.AspNetCore;

namespace PutridParrot.MultiTenant.Tests;

/// <summary>Tenants that use the same cache keys must never see each other's entries.</summary>
public sealed class CacheTests : IAsyncDisposable
{
    private readonly Guid _acme = Guid.NewGuid();
    private readonly Guid _globex = Guid.NewGuid();
    private readonly ServiceProvider _services;

    public CacheTests()
    {
        var services = new ServiceCollection();
        services.AddMemoryCache();
        services.AddDistributedMemoryCache();
        services.AddHybridCache();
        services.AddMultiTenant();
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task Hybrid_entries_are_separate()
    {
        Assert.Equal("acme", await HybridAsync(_acme, "acme"));
        Assert.Equal("globex", await HybridAsync(_globex, "globex"));
        Assert.Equal("acme", await HybridAsync(_acme, "not used"));

        await AsAsync<TenantHybridCache>(_globex, c => c.SetAsync("key", "changed").AsTask());
        Assert.Equal("acme", await HybridAsync(_acme, "not used"));
        Assert.Equal("changed", await HybridAsync(_globex, "not used"));

        await AsAsync<TenantHybridCache>(_globex, c => c.RemoveAsync("key").AsTask());
        Assert.Equal("acme", await HybridAsync(_acme, "not used"));
        Assert.Equal("fresh", await HybridAsync(_globex, "fresh"));
    }

    [Theory, InlineData("tag"), InlineData("*")]
    public async Task Hybrid_tags_are_separate(string tag)
    {
        await HybridAsync(_acme, "acme");
        await HybridAsync(_globex, "globex");
        await _services.GetRequiredService<HybridCache>().SetAsync("shared", "shared", tags: ["tag"]);

        await AsAsync<TenantHybridCache>(_globex, c => c.RemoveByTagAsync(tag).AsTask());
        Assert.Equal("acme", await HybridAsync(_acme, "not used"));
        Assert.Equal("fresh", await HybridAsync(_globex, "fresh"));
        Assert.Equal("shared", await _services.GetRequiredService<HybridCache>().GetOrCreateAsync("shared", _ => ValueTask.FromResult("not used")));
    }

    [Fact]
    public async Task Hybrid_calls_at_the_same_time_are_separate()
    {
        // HybridCache runs one factory for all who ask for a key at once: that must not join two tenants.
        var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(async i =>
        {
            var tenant = i % 2 == 0 ? _acme : _globex;
            return (tenant, value: await HybridAsync(tenant, tenant.ToString(), delay: 50));
        }));
        Assert.All(results, r => Assert.Equal(r.tenant.ToString(), r.value));
    }

    [Fact]
    public async Task Distributed_entries_are_separate()
    {
        await AsAsync<TenantDistributedCache>(_acme, c => c.SetStringAsync("key", "acme"));
        await AsAsync<TenantDistributedCache>(_globex, async c =>
        {
            Assert.Null(await c.GetStringAsync("key"));
            Assert.Null(c.GetString("key"));
            c.SetString("key", "globex");
            await c.RefreshAsync("key");
            c.Refresh("key");
            Assert.Equal("globex", await c.GetStringAsync("key"));
            await c.RemoveAsync("key");
            c.Remove("key");
            Assert.Null(await c.GetStringAsync("key"));
        });
        await AsAsync<TenantDistributedCache>(_acme, async c => Assert.Equal("acme", await c.GetStringAsync("key")));
        Assert.Null(await _services.GetRequiredService<IDistributedCache>().GetStringAsync("key"));
    }

    [Fact]
    public async Task Memory_entries_are_separate_and_outlive_the_scope()
    {
        await AsAsync<TenantMemoryCache>(_acme, c => Task.FromResult(c.Set("key", "acme")));
        await AsAsync<TenantMemoryCache>(_globex, c =>
        {
            Assert.False(c.TryGetValue("key", out _));
            Assert.Equal("globex", c.GetOrCreate("key", _ => "globex"));
            c.Remove("key");
            Assert.Null(c.Get("key"));
            return Task.CompletedTask;
        });
        await AsAsync<TenantMemoryCache>(_acme, c =>
        {
            Assert.Equal("acme", c.Get("key"));
            return Task.CompletedTask;
        });
        Assert.Null(_services.GetRequiredService<IMemoryCache>().Get("key"));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Without_a_tenant_every_call_throws(bool system)
    {
        async Task Check(IServiceProvider services)
        {
            var hybrid = services.GetRequiredService<TenantHybridCache>();
            await Assert.ThrowsAsync<TenantException>(async () => await hybrid.GetOrCreateAsync("key", _ => ValueTask.FromResult(1)));
            await Assert.ThrowsAsync<TenantException>(async () => await hybrid.SetAsync("key", 1));
            await Assert.ThrowsAsync<TenantException>(async () => await hybrid.RemoveAsync("key"));
            await Assert.ThrowsAsync<TenantException>(async () => await hybrid.RemoveByTagAsync("*"));
            await Assert.ThrowsAsync<TenantException>(() => services.GetRequiredService<TenantDistributedCache>().GetStringAsync("key"));
            Assert.Throws<TenantException>(() => services.GetRequiredService<TenantMemoryCache>().Get("key"));
        }

        if (system)
        {
            await _services.GetRequiredService<ITenantScopeFactory>().RunAsSystemAsync("test", (services, _) => Check(services));
            return;
        }
        await using var scope = _services.CreateAsyncScope();
        await Check(scope.ServiceProvider);
    }

    [Fact]
    public async Task Output_is_separate()
    {
        await using var app = await StartAsync();
        var acme = await GetAsync(app, _acme);
        var globex = await GetAsync(app, _globex);
        var nobody = await GetAsync(app, null);
        Assert.StartsWith(_acme.ToString(), acme);
        Assert.StartsWith(_globex.ToString(), globex);
        Assert.StartsWith("nobody", nobody);

        Assert.Equal(acme, await GetAsync(app, _acme)); // the same response again, so it was cached
        Assert.Equal(globex, await GetAsync(app, _globex));
        Assert.Equal(nobody, await GetAsync(app, null));
    }

    [Fact]
    public async Task Output_caching_before_the_tenant_is_known_fails()
    {
        await using var app = await StartAsync(wrongOrder: true);
        Assert.Contains("UseMultiTenant must come before", (await Assert.ThrowsAsync<InvalidOperationException>(() => GetAsync(app, _acme))).Message);
    }

    // ---------- Helpers ----------

    private Task AsAsync<T>(Guid tenant, Func<T, Task> work) where T : notnull =>
        _services.GetRequiredService<ITenantScopeFactory>().RunAsync(tenant, (services, _) => work(services.GetRequiredService<T>()));

    private Task<string> HybridAsync(Guid tenant, string value, int delay = 0) =>
        _services.GetRequiredService<ITenantScopeFactory>().RunAsync(tenant, (services, _) =>
            services.GetRequiredService<TenantHybridCache>().GetOrCreateAsync("key", async ct =>
            {
                await Task.Delay(delay, ct);
                return value;
            }, tags: ["tag"]).AsTask());

    private static async Task<WebApplication> StartAsync(bool wrongOrder = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddMultiTenant(t => t.ResolveWith(new TrustedHeader()));
        builder.Services.AddOutputCache(o => o.AddPolicy("tenant", p => p.VaryByTenant()));

        var app = builder.Build();
        if (wrongOrder) app.UseOutputCache();
        app.UseMultiTenant();
        if (!wrongOrder) app.UseOutputCache();
        app.MapGet("/", (ITenantContext tenant) => $"{tenant.TenantId?.ToString() ?? "nobody"} {Guid.NewGuid()}").CacheOutput("tenant");
        await app.StartAsync();
        return app;
    }

    private static async Task<string> GetAsync(WebApplication app, Guid? tenant)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        if (tenant is { } id) request.Headers.Add("Tenant", id.ToString());
        return await (await app.GetTestClient().SendAsync(request)).Content.ReadAsStringAsync();
    }

    private sealed class TrustedHeader : ITenantResolver
    {
        public bool IsTrusted => true;
        public ValueTask<string?> ResolveAsync(HttpContext http) => new(http.Request.Headers["Tenant"].ToString());
    }
}
