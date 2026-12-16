using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PutridParrot.MultiTenant.AspNetCore;

namespace PutridParrot.MultiTenant.Tests;

public sealed class ResolutionTests
{
    private static readonly Guid Acme = Guid.NewGuid();
    private static readonly Guid Globex = Guid.NewGuid();

    [Fact]
    public async Task A_claim_sets_the_tenant()
    {
        await using var app = await StartAsync(t => t.ResolveFromClaim("tenant_id"));
        Assert.Equal(Acme.ToString(), await GetAsync(app, "/open", tenantClaim: Acme.ToString()));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Removing_a_user_takes_effect_at_once_if_claims_are_checked(bool checkAccess)
    {
        var members = new Members { Allowed = true };
        await using var app = await StartAsync(t =>
        {
            t.ResolveFromClaim("tenant_id", checkAccess).ValidateAccessWith<ClaimCheck>();
            t.Services.AddSingleton(members);
        });
        Task<HttpResponseMessage> Send() => SendAsync(app, "/needs-tenant", "sam", Acme.ToString());

        Assert.Equal(HttpStatusCode.OK, (await Send()).StatusCode);
        members.Allowed = false; // the token still says Acme
        Assert.Equal(checkAccess ? HttpStatusCode.Forbidden : HttpStatusCode.OK, (await Send()).StatusCode);
        members.Allowed = true;
        Assert.Equal(Acme.ToString(), await (await Send()).Content.ReadAsStringAsync());
        Assert.Equal(checkAccess ? 3 : 0, members.Checks);
    }

    [Fact]
    public async Task A_checked_claim_that_is_missing_is_not_sent_to_the_validator()
    {
        var members = new Members { Allowed = true };
        await using var app = await StartAsync(t =>
        {
            t.ResolveFromClaim("tenant_id", checkAccess: true).ValidateAccessWith<ClaimCheck>();
            t.Services.AddSingleton(members);
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(app, "/needs-tenant", "sam")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(app, "/needs-tenant", null)).StatusCode);
        Assert.Equal("none", await GetAsync(app, "/open"));
        Assert.Equal(0, members.Checks);
    }

    [Theory]
    [InlineData(null, null, HttpStatusCode.Unauthorized)] // not signed in
    [InlineData("sam", null, HttpStatusCode.Forbidden)] // no tenant
    [InlineData("sam", "nonsense", HttpStatusCode.Forbidden)]
    [InlineData("sam", "00000000-0000-0000-0000-000000000000", HttpStatusCode.Forbidden)]
    public async Task A_missing_or_bad_claim_is_refused(string? user, string? claim, HttpStatusCode expected)
    {
        await using var app = await StartAsync(t => t.ResolveFromClaim("tenant_id"));
        Assert.Equal(expected, (await SendAsync(app, "/needs-tenant", user, claim)).StatusCode);
    }

    [Theory]
    [InlineData("/r/acme/needs-tenant", "sam", HttpStatusCode.OK)]
    [InlineData("/r/globex/needs-tenant", "sam", HttpStatusCode.Forbidden)] // exists, but isn't Sam's
    [InlineData("/r/unknown/needs-tenant", "sam", HttpStatusCode.Forbidden)] // looks the same as one that isn't theirs
    [InlineData("/r/globex/open", "sam", HttpStatusCode.Forbidden)] // refused even where no tenant is needed
    [InlineData("/r/acme/needs-tenant", null, HttpStatusCode.Unauthorized)]
    public async Task A_route_tenant_is_checked(string path, string? user, HttpStatusCode expected)
    {
        await using var app = await StartAsync(t => t.ResolveFromRoute("tenant").ValidateAccessWith<Membership>());
        Assert.Equal(expected, (await SendAsync(app, path, user)).StatusCode);
    }

    [Fact]
    public async Task An_anonymous_visitor_continues_without_a_tenant()
    {
        await using var app = await StartAsync(t => t.ResolveFromRoute("tenant").ValidateAccessWith<Membership>());
        Assert.Equal("none", await GetAsync(app, "/r/acme/open", user: null));
    }

    [Fact]
    public async Task A_forged_header_is_refused()
    {
        await using var app = await StartAsync(t => t.ResolveFromHeader("X-Tenant").ValidateAccessWith<Membership>());
        Assert.Equal(Acme.ToString(), await GetAsync(app, "/open", header: "acme"));
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(app, "/open", "sam", header: "globex")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(app, "/open", "sam", header: Globex.ToString())).StatusCode);
    }

    [Theory]
    [InlineData("acme.example.com", true)]
    [InlineData("ACME.Example.com", true)]
    [InlineData("www.example.com", false)]
    [InlineData("example.com", false)]
    [InlineData("acme.evil.com", false)]
    [InlineData("acmeexample.com", false)]
    public async Task A_subdomain_sets_the_tenant(string host, bool found)
    {
        await using var app = await StartAsync(t => t.ResolveFromSubdomain("example.com", "www").ValidateAccessWith<Membership>());
        Assert.Equal(found ? Acme.ToString() : "none", await GetAsync(app, "/open", host: host));
    }

    [Fact]
    public async Task The_first_resolver_to_find_a_tenant_wins_and_a_refusal_does_not_fall_through()
    {
        await using var app = await StartAsync(t => t.ResolveFromHeader("X-Tenant").ResolveFromClaim("tenant_id").ValidateAccessWith<Membership>());
        Assert.Equal(Globex.ToString(), await GetAsync(app, "/open", tenantClaim: Globex.ToString()));
        Assert.Equal(Acme.ToString(), await GetAsync(app, "/open", tenantClaim: Globex.ToString(), header: "acme"));
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(app, "/open", "sam", Acme.ToString(), header: "globex")).StatusCode);
    }

    [Fact]
    public async Task Untrusted_resolvers_need_a_validator() =>
        Assert.Contains("ITenantAccessValidator", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StartAsync(t => t.ResolveFromHeader("X-Tenant")))).Message);

    [Fact]
    public async Task Checked_claims_need_a_validator() =>
        Assert.Contains("ITenantAccessValidator", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StartAsync(t => t.ResolveFromClaim("tenant_id", checkAccess: true)))).Message);

    [Fact]
    public Task At_least_one_resolver_is_needed() =>
        Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(_ => { }));

    private sealed class Members
    {
        public bool Allowed { get; set; }
        public int Checks { get; set; }
    }

    private sealed class ClaimCheck(Members members) : ITenantAccessValidator
    {
        public ValueTask<Guid?> ValidateAsync(HttpContext http, string identifier, CancellationToken cancellationToken)
        {
            members.Checks++;
            return new(members.Allowed && Guid.TryParse(identifier, out var id) ? id : null);
        }
    }

    private sealed class Membership : ITenantAccessValidator
    {
        public ValueTask<Guid?> ValidateAsync(HttpContext http, string identifier, CancellationToken cancellationToken) =>
            new(http.User.Identity?.Name == "sam" && identifier.Equals("acme", StringComparison.OrdinalIgnoreCase) ? Acme : null);
    }

    private static async Task<WebApplication> StartAsync(Action<MultiTenantBuilder> configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddMultiTenant(configure);

        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseMultiTenant();
        app.UseAuthorization();
        var show = (ITenantContext tenant) => tenant.TenantId?.ToString() ?? "none";
        app.MapGet("/open", show);
        app.MapGet("/needs-tenant", show).RequireTenant();
        app.MapGet("/r/{tenant}/open", show);
        app.MapGet("/r/{tenant}/needs-tenant", show).RequireTenant();
        await app.StartAsync();
        return app;
    }

    private static async Task<string> GetAsync(WebApplication app, string path, string? user = "sam", string? tenantClaim = null, string? header = null, string? host = null)
    {
        var response = await SendAsync(app, path, user, tenantClaim, header, host);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static Task<HttpResponseMessage> SendAsync(WebApplication app, string path, string? user, string? tenantClaim = null, string? header = null, string? host = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (user is not null) request.Headers.Add("Test-User", user);
        if (tenantClaim is not null) request.Headers.Add("Test-Tenant-Claim", tenantClaim);
        if (header is not null) request.Headers.Add("X-Tenant", header);
        if (host is not null) request.Headers.Host = host;
        return app.GetTestClient().SendAsync(request);
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers["Test-User"].ToString() is not { Length: > 0 } user)
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], Scheme.Name);
            if (Request.Headers["Test-Tenant-Claim"].ToString() is { Length: > 0 } tenant)
                identity.AddClaim(new Claim("tenant_id", tenant));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
