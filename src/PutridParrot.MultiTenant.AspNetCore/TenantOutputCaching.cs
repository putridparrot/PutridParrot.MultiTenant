using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;

namespace PutridParrot.MultiTenant.AspNetCore;

/// <summary>Output caching that keeps each tenant's responses separate.</summary>
public static class TenantOutputCacheExtensions
{
    /// <summary>
    /// Caches a separate response for each tenant, and one for requests without a tenant. Needs <c>UseMultiTenant</c>
    /// before <c>UseOutputCache</c>. Responses that differ between users of one tenant must vary by user as well.
    /// </summary>
    public static OutputCachePolicyBuilder VaryByTenant(this OutputCachePolicyBuilder policy) =>
        policy.VaryByValue(http =>
        {
            if (!http.Items.ContainsKey(MultiTenantMiddleware.HasRun))
                throw new InvalidOperationException("This output cache policy varies by tenant, so UseMultiTenant must come before UseOutputCache.");
            // A name no other VaryByValue will use, as it would replace this.
            return new KeyValuePair<string, string>("PutridParrot.MultiTenant", http.RequestServices.GetRequiredService<ITenantContext>().TenantId?.ToString() ?? "");
        });
}
