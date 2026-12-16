using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PutridParrot.MultiTenant.AspNetCore;

internal sealed partial class MultiTenantMiddleware(RequestDelegate next, IEnumerable<ITenantResolver> resolvers, ILogger<MultiTenantMiddleware> logger)
{
    /// <summary>Marks requests this has seen, so that what depends on it can tell when the order is wrong.</summary>
    public static readonly object HasRun = new();

    private readonly ITenantResolver[] _resolvers = [.. resolvers];

    public async Task InvokeAsync(HttpContext http, ITenantContext tenant)
    {
        http.Items[HasRun] = true;
        foreach (var resolver in _resolvers)
        {
            var identifier = await resolver.ResolveAsync(http);
            if (string.IsNullOrWhiteSpace(identifier))
                continue;

            var tenantId = await AuthoriseAsync(http, resolver, identifier);
            if (tenantId is { } id && id != Guid.Empty)
            {
                tenant.Set(id);
                break;
            }

            // The request named a tenant it can't have. Trying the next resolver could quietly serve a different
            // tenant than the one asked for, so stop here.
            LogRefused(resolver.GetType().Name);
            if (http.User.Identity?.IsAuthenticated == true)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            // An anonymous visitor carries on without a tenant, so a login page still works and protected endpoints
            // still ask them to sign in.
            break;
        }

        await next(http);
    }

    private static async ValueTask<Guid?> AuthoriseAsync(HttpContext http, ITenantResolver resolver, string identifier)
    {
        if (resolver.IsTrusted)
            return Guid.TryParse(identifier, out var id) ? id : null;

        var validator = http.RequestServices.GetRequiredService<ITenantAccessValidator>();
        return await validator.ValidateAsync(http, identifier, http.RequestAborted);
    }

    // The identifier is the caller's text, so it isn't logged.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused the tenant named in the request (found by {Resolver})")]
    private partial void LogRefused(string resolver);
}
