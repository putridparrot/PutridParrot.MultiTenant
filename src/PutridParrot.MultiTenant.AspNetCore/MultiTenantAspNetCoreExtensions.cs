using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace PutridParrot.MultiTenant.AspNetCore;

/// <summary>Adds tenant resolution to ASP.NET Core. Resolvers are tried in the order they are added; the first to find a tenant wins.</summary>
public static class MultiTenantAspNetCoreExtensions
{
    /// <summary>Takes the tenant from a claim of the signed-in user.</summary>
    /// <param name="builder">The builder.</param>
    /// <param name="claimType">The claim that holds the tenant's id.</param>
    /// <param name="checkAccess">
    /// False trusts the claim for as long as the user's token or cookie lasts, so someone removed from a tenant keeps
    /// their access until then. True asks your <see cref="ITenantAccessValidator"/> on every request, with the claim's
    /// value as the identifier.
    /// </param>
    public static MultiTenantBuilder ResolveFromClaim(this MultiTenantBuilder builder, string claimType, bool checkAccess = false) =>
        builder.ResolveWith(new ClaimTenantResolver(claimType, checkAccess));

    /// <summary>Takes the tenant from a route parameter, such as <c>/w/{workspace}/projects</c>.</summary>
    public static MultiTenantBuilder ResolveFromRoute(this MultiTenantBuilder builder, string routeParameter) =>
        builder.ResolveWith(new RouteTenantResolver(routeParameter));

    /// <summary>Takes the tenant from a request header.</summary>
    public static MultiTenantBuilder ResolveFromHeader(this MultiTenantBuilder builder, string headerName) =>
        builder.ResolveWith(new HeaderTenantResolver(headerName));

    /// <summary>Takes the tenant from the subdomain: <c>acme</c> in <c>acme.example.com</c>.</summary>
    /// <param name="builder">The builder.</param>
    /// <param name="baseDomain">The domain tenants are under, such as <c>example.com</c>.</param>
    /// <param name="except">Subdomains that aren't tenants, such as <c>www</c>.</param>
    public static MultiTenantBuilder ResolveFromSubdomain(this MultiTenantBuilder builder, string baseDomain, params string[] except) =>
        builder.ResolveWith(new SubdomainTenantResolver(baseDomain, except));

    /// <summary>Adds a resolver of your own.</summary>
    public static MultiTenantBuilder ResolveWith(this MultiTenantBuilder builder, ITenantResolver resolver)
    {
        builder.Services.AddSingleton(resolver);
        return builder;
    }

    /// <summary>Sets what decides whether a user may use the tenant a request names. Required by every resolver except claims, and by those too with <c>checkAccess</c>.</summary>
    public static MultiTenantBuilder ValidateAccessWith<TValidator>(this MultiTenantBuilder builder)
        where TValidator : class, ITenantAccessValidator
    {
        builder.Services.AddScoped<ITenantAccessValidator, TValidator>();
        return builder;
    }

    /// <summary>
    /// Finds and sets each request's tenant. Put it after <c>UseAuthentication</c> and before <c>UseAuthorization</c>
    /// (and before <c>UseRateLimiter</c> if limits are per tenant).
    /// </summary>
    public static IApplicationBuilder UseMultiTenant(this IApplicationBuilder app)
    {
        var resolvers = app.ApplicationServices.GetServices<ITenantResolver>().ToList();
        if (resolvers.Count == 0)
            throw new InvalidOperationException("No tenant resolver is configured. Add one, such as AddMultiTenant(t => t.ResolveFromClaim(\"tenant_id\")).");

        if (resolvers.Any(resolver => !resolver.IsTrusted) &&
            app.ApplicationServices.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ITenantAccessValidator)) == false)
        {
            throw new InvalidOperationException(
                "Callers can put any tenant in a route, header or subdomain, so an ITenantAccessValidator must check it, as it must a claim with checkAccess. Add one with ValidateAccessWith<T>().");
        }

        return app.UseMiddleware<MultiTenantMiddleware>();
    }

    /// <summary>
    /// Refuses requests that have no tenant: 401 when not signed in, otherwise 403. Being an endpoint's own
    /// authorization policy, it replaces the app's fallback policy there, so it also requires a signed-in user
    /// unless <paramref name="allowAnonymous"/> says otherwise.
    /// </summary>
    public static TBuilder RequireTenant<TBuilder>(this TBuilder endpoints, bool allowAnonymous = false)
        where TBuilder : IEndpointConventionBuilder =>
        endpoints.RequireAuthorization(policy =>
        {
            if (!allowAnonymous)
                policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context =>
                context.Resource is HttpContext http && http.RequestServices.GetRequiredService<ITenantContext>().TenantId is not null);
        });
}
