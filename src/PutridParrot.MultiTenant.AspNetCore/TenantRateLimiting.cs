using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace PutridParrot.MultiTenant.AspNetCore;

/// <summary>How many requests are allowed, refilled every <paramref name="Period"/>.</summary>
/// <param name="Requests">Requests allowed per period.</param>
/// <param name="Period">How often the allowance is refilled.</param>
public sealed record TenantRateLimit(int Requests, TimeSpan Period)
{
    /// <summary>The most that can be saved up for a burst. The same as <see cref="Requests"/> when null.</summary>
    public int? Burst { get; init; }
}

/// <summary>Rate limits that give each tenant an allowance of its own.</summary>
public static class TenantRateLimiterOptionsExtensions
{
    /// <summary>
    /// Adds a rate limiting policy with a separate allowance for each tenant, so a busy one can't use up another's.
    /// Needs <c>UseMultiTenant</c> before <c>UseRateLimiter</c>. Allowances are kept in memory: each instance of the
    /// app counts separately.
    /// </summary>
    /// <param name="options">The rate limiter's options.</param>
    /// <param name="policyName">The name to give <c>RequireRateLimiting</c>.</param>
    /// <param name="limitFor">
    /// The limit of a tenant. Called on every request, so it must be quick: read the tenant's plan from a claim or a
    /// cache, not the database. When it returns a different limit the tenant starts again with a full allowance.
    /// </param>
    /// <param name="withoutTenant">The limit, per remote IP address, of requests that have no tenant.</param>
    public static RateLimiterOptions AddTenantPolicy(
        this RateLimiterOptions options, string policyName, Func<HttpContext, Guid, TenantRateLimit> limitFor, TenantRateLimit withoutTenant) =>
        options.AddPolicy(policyName, http =>
        {
            if (!http.Items.ContainsKey(MultiTenantMiddleware.HasRun))
                throw new InvalidOperationException($"The rate limiting policy '{policyName}' is per tenant, so UseMultiTenant must come before UseRateLimiter.");

            var key = http.RequestServices.GetRequiredService<ITenantContext>().TenantId is { } tenantId
                ? new PartitionKey(tenantId, null, limitFor(http, tenantId))
                : new PartitionKey(null, http.Connection.RemoteIpAddress?.ToString(), withoutTenant);

            return RateLimitPartition.GetTokenBucketLimiter(key, static key => new TokenBucketRateLimiterOptions
            {
                TokenLimit = key.Limit.Burst ?? key.Limit.Requests,
                TokensPerPeriod = key.Limit.Requests,
                ReplenishmentPeriod = key.Limit.Period,
                QueueLimit = 0
            });
        });

    // The limit is part of the key because a limiter keeps the limit it was created with.
    private sealed record PartitionKey(Guid? TenantId, string? Address, TenantRateLimit Limit);
}
