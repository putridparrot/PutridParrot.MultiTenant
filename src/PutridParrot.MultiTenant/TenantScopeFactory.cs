using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PutridParrot.MultiTenant;

/// <summary>
/// Runs work for a given tenant, or across tenants, in a dependency injection scope of its own. For background jobs,
/// message handlers, and requests that need to act for another tenant. The new scope takes nothing from the caller's:
/// resolve what the work needs (the DbContext above all) from the service provider it is given.
/// </summary>
public interface ITenantScopeFactory
{
    /// <summary>Runs <paramref name="work"/> for one tenant.</summary>
    Task RunAsync(Guid tenantId, Func<IServiceProvider, CancellationToken, Task> work, CancellationToken cancellationToken = default);

    /// <summary>Runs <paramref name="work"/> for one tenant and returns its result.</summary>
    Task<T> RunAsync<T>(Guid tenantId, Func<IServiceProvider, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default);

    /// <summary>Runs <paramref name="work"/> across tenants. The reason is logged.</summary>
    Task RunAsSystemAsync(string reason, Func<IServiceProvider, CancellationToken, Task> work, CancellationToken cancellationToken = default);

    /// <summary>Runs <paramref name="work"/> across tenants and returns its result. The reason is logged.</summary>
    Task<T> RunAsSystemAsync<T>(string reason, Func<IServiceProvider, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default);
}

internal sealed partial class TenantScopeFactory(IServiceScopeFactory scopes, ILogger<TenantScopeFactory> logger) : ITenantScopeFactory
{
    public Task RunAsync(Guid tenantId, Func<IServiceProvider, CancellationToken, Task> work, CancellationToken cancellationToken = default) =>
        InScopeAsync(tenant => tenant.Set(tenantId), WithResult(work), cancellationToken);

    public Task<T> RunAsync<T>(Guid tenantId, Func<IServiceProvider, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default) =>
        InScopeAsync(tenant => tenant.Set(tenantId), work, cancellationToken);

    public Task RunAsSystemAsync(string reason, Func<IServiceProvider, CancellationToken, Task> work, CancellationToken cancellationToken = default) =>
        RunAsSystemAsync(reason, WithResult(work), cancellationToken);

    public Task<T> RunAsSystemAsync<T>(string reason, Func<IServiceProvider, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        LogSystemScope(reason);
        return InScopeAsync(tenant => tenant.EnterSystem(), work, cancellationToken);
    }

    private async Task<T> InScopeAsync<T>(Action<TenantContext> enter, Func<IServiceProvider, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        enter(scope.ServiceProvider.GetRequiredService<TenantContext>());
        return await work(scope.ServiceProvider, cancellationToken);
    }

    private static Func<IServiceProvider, CancellationToken, Task<bool>> WithResult(Func<IServiceProvider, CancellationToken, Task> work) =>
        async (services, cancellationToken) =>
        {
            await work(services, cancellationToken);
            return true;
        };

    [LoggerMessage(Level = LogLevel.Information, Message = "Working across tenants: {Reason}")]
    private partial void LogSystemScope(string reason);
}
