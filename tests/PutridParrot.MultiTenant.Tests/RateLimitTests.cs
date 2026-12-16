using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PutridParrot.MultiTenant.AspNetCore;

namespace PutridParrot.MultiTenant.Tests;

public sealed class RateLimitTests
{
    private static readonly TimeSpan Long = TimeSpan.FromHours(1); // never refills during a test
    private readonly Guid _acme = Guid.NewGuid();
    private readonly Guid _globex = Guid.NewGuid();

    [Fact]
    public async Task One_tenant_using_up_its_allowance_does_not_affect_another()
    {
        await using var app = await StartAsync((_, _) => new(2, Long));
        Assert.Equal((int[])[200, 200, 429], await SendAsync(app, _acme, 3));
        Assert.Equal((int[])[200, 200, 429], await SendAsync(app, _globex, 3));
    }

    [Fact]
    public async Task Each_tenant_can_have_its_own_limit()
    {
        await using var app = await StartAsync((_, tenant) => tenant == _acme ? new(1, Long) { Burst = 3 } : new(1, Long));
        Assert.Equal((int[])[200, 200, 200, 429], await SendAsync(app, _acme, 4));
        Assert.Equal((int[])[200, 429], await SendAsync(app, _globex, 2));
    }

    [Fact]
    public async Task A_changed_limit_applies_at_once()
    {
        var limit = 1;
        await using var app = await StartAsync((_, _) => new(limit, Long));
        Assert.Equal((int[])[200, 429], await SendAsync(app, _acme, 2));
        limit = 2; // upgraded
        Assert.Equal((int[])[200, 200, 429], await SendAsync(app, _acme, 3));
    }

    [Fact]
    public async Task The_allowance_is_refilled()
    {
        await using var app = await StartAsync((_, _) => new(1, TimeSpan.FromSeconds(1)));
        Assert.Equal((int[])[200], await SendAsync(app, _acme, 1));
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await Task.Delay(200);
            if ((await SendAsync(app, _acme, 1))[0] == 200)
                return;
        }
        Assert.Fail("Never refilled.");
    }

    [Fact]
    public async Task Policies_count_separately()
    {
        await using var app = await StartAsync((_, _) => new(1, Long));
        Assert.Equal((int[])[200, 429], await SendAsync(app, _acme, 2));
        Assert.Equal((int[])[200, 429], await SendAsync(app, _acme, 2, "/other"));
    }

    [Fact]
    public async Task Requests_without_a_tenant_are_limited_by_address()
    {
        await using var app = await StartAsync((_, _) => new(5, Long));
        Assert.Equal((int[])[200, 429], await SendAsync(app, null, 2, address: "192.0.2.1"));
        Assert.Equal((int[])[200, 429], await SendAsync(app, null, 2, address: "192.0.2.2"));
        Assert.Equal((int[])[200], await SendAsync(app, _acme, 1, address: "192.0.2.1"));
    }

    [Fact]
    public async Task Limiting_before_the_tenant_is_known_fails()
    {
        await using var app = await StartAsync((_, _) => new(1, Long), wrongOrder: true);
        Assert.Contains("UseMultiTenant must come before", (await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(app, _acme, 1))).Message);
    }

    private static async Task<WebApplication> StartAsync(Func<HttpContext, Guid, TenantRateLimit> limitFor, bool wrongOrder = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddMultiTenant(t => t.ResolveWith(new TrustedHeader()));
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddTenantPolicy("api", limitFor, withoutTenant: new(1, Long));
            o.AddTenantPolicy("other", limitFor, withoutTenant: new(1, Long));
        });

        var app = builder.Build();
        app.Use((http, next) =>
        {
            http.Connection.RemoteIpAddress = IPAddress.Parse(http.Request.Headers["Test-Address"].ToString());
            return next(http);
        });
        app.UseRouting();
        if (wrongOrder) app.UseRateLimiter();
        app.UseMultiTenant();
        if (!wrongOrder) app.UseRateLimiter();
        app.MapGet("/", () => "ok").RequireRateLimiting("api");
        app.MapGet("/other", () => "ok").RequireRateLimiting("other");
        await app.StartAsync();
        return app;
    }

    private static async Task<int[]> SendAsync(WebApplication app, Guid? tenant, int count, string path = "/", string address = "192.0.2.1")
    {
        var statuses = new int[count];
        for (var i = 0; i < count; i++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Test-Address", address);
            if (tenant is { } id) request.Headers.Add("Tenant", id.ToString());
            statuses[i] = (int)(await app.GetTestClient().SendAsync(request)).StatusCode;
        }
        return statuses;
    }

    /// <summary>Stands in for a claim, without needing sign-in.</summary>
    private sealed class TrustedHeader : ITenantResolver
    {
        public bool IsTrusted => true;
        public ValueTask<string?> ResolveAsync(HttpContext http) => new(http.Request.Headers["Tenant"].ToString());
    }
}
