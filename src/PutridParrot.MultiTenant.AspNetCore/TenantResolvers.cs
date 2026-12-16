using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace PutridParrot.MultiTenant.AspNetCore;

/// <summary>
/// Finds which tenant a request names. It says what was asked for, not whether the user may have it: unless
/// <see cref="IsTrusted"/>, the answer is passed to <see cref="ITenantAccessValidator"/>.
/// </summary>
public interface ITenantResolver
{
    /// <summary>
    /// True only when the caller can't choose the value, such as a claim in a signed token. A trusted value must be
    /// the tenant's id (a <see cref="Guid"/>) and is used without further checks.
    /// </summary>
    bool IsTrusted => false;

    /// <summary>The tenant identifier in the request, or null when this resolver finds none.</summary>
    ValueTask<string?> ResolveAsync(HttpContext http);
}

/// <summary>Turns a tenant identifier taken from a request into a tenant id, if the current user may use that tenant.</summary>
public interface ITenantAccessValidator
{
    /// <summary>
    /// Returns the tenant's id, or null to refuse: the tenant doesn't exist, is suspended, or isn't this user's.
    /// The user may be anonymous, and no tenant is set yet, so tenant-filtered queries return nothing here.
    /// </summary>
    /// <param name="http">The request, with its user.</param>
    /// <param name="identifier">What the request asked for, exactly as sent.</param>
    /// <param name="cancellationToken">Cancelled when the request is.</param>
    ValueTask<Guid?> ValidateAsync(HttpContext http, string identifier, CancellationToken cancellationToken);
}

internal sealed class ClaimTenantResolver(string claimType, bool checkAccess) : ITenantResolver
{
    public bool IsTrusted => !checkAccess;

    public ValueTask<string?> ResolveAsync(HttpContext http)
    {
        // Only claims from an identity that has actually been authenticated count.
        var values = http.User.Identities
            .Where(identity => identity.IsAuthenticated)
            .SelectMany(identity => identity.FindAll(claimType))
            .Select(claim => claim.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return values.Count <= 1
            ? new(values.SingleOrDefault())
            : throw new TenantException($"The user has several different '{claimType}' claims, so which tenant to use is ambiguous.");
    }
}

internal sealed class RouteTenantResolver(string routeParameter) : ITenantResolver
{
    public ValueTask<string?> ResolveAsync(HttpContext http) => new(http.GetRouteValue(routeParameter) as string);
}

internal sealed class HeaderTenantResolver(string headerName) : ITenantResolver
{
    public ValueTask<string?> ResolveAsync(HttpContext http) =>
        new(http.Request.Headers.TryGetValue(headerName, out var values) ? values.ToString() : null);
}

internal sealed class SubdomainTenantResolver(string baseDomain, string[] except) : ITenantResolver
{
    private readonly string _suffix = "." + baseDomain.Trim('.');

    public ValueTask<string?> ResolveAsync(HttpContext http)
    {
        var host = http.Request.Host.Host;
        if (!host.EndsWith(_suffix, StringComparison.OrdinalIgnoreCase))
            return new((string?)null);

        var subdomain = host[..^_suffix.Length];
        return new(except.Contains(subdomain, StringComparer.OrdinalIgnoreCase) ? null : subdomain);
    }
}
