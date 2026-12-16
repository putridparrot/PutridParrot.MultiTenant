using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using PutridParrot.MultiTenant.EntityFrameworkCore;
using PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

namespace PutridParrot.MultiTenant.Tests;

/// <summary>The context's own rules, and mistakes that must fail loudly. No database needed.</summary>
public sealed class SetupTests
{
    private const string NoDatabase = "Host=unused";

    [Fact]
    public void The_tenant_can_be_set_once()
    {
        var tenant = new TenantContext();
        var id = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => tenant.Set(Guid.Empty));
        tenant.Set(id);
        tenant.Set(id); // the same again is harmless
        Assert.Throws<TenantException>(() => tenant.Set(Guid.NewGuid()));
        Assert.Equal(id, tenant.TenantId);
    }

    [Fact]
    public async Task Scopes_are_separate_from_the_callers()
    {
        await using var services = new ServiceCollection().AddMultiTenant().Services.BuildServiceProvider(validateScopes: true);
        await using var outer = services.CreateAsyncScope();
        var outerTenant = outer.ServiceProvider.GetRequiredService<ITenantContext>();
        outerTenant.Set(Guid.NewGuid());

        var scopes = outer.ServiceProvider.GetRequiredService<ITenantScopeFactory>();
        var other = Guid.NewGuid();
        Assert.Equal(other, await scopes.RunAsync(other, (sp, _) => Task.FromResult(sp.GetRequiredService<ITenantContext>().TenantId)));
        Assert.NotEqual(other, outerTenant.TenantId);

        await scopes.RunAsSystemAsync("test", (sp, _) =>
        {
            var tenant = sp.GetRequiredService<ITenantContext>();
            Assert.True(tenant.IsSystem);
            Assert.Null(tenant.TenantId);
            Assert.Throws<TenantException>(() => tenant.Set(other));
            return Task.CompletedTask;
        });
        await Assert.ThrowsAsync<ArgumentException>(() => scopes.RunAsSystemAsync(" ", (_, _) => Task.CompletedTask));
    }

    [Fact]
    public void Forgetting_the_filters_fails()
    {
        using var db = new ForgetfulDbContext(Options<ForgetfulDbContext>());
        Assert.Contains("ApplyTenantFilters", Assert.Throws<InvalidOperationException>(() => db.Model).Message);
    }

    [Fact]
    public void A_filter_below_the_root_of_a_hierarchy_fails()
    {
        using var db = new HierarchyDbContext(Options<HierarchyDbContext>());
        Assert.Contains("implement ITenantOwned there", Assert.Throws<InvalidOperationException>(() => db.Model).Message);
    }

    public static TheoryData<string, bool> Pools => new()
    {
        { "pool", false }, { "pool", true }, { "factory", false }, { "factory", true }, { "postgres", false }, { "postgres", true }
    };

    // An unpooled context goes first, because EF Core then reuses its internal services without validating the options.
    [Theory, MemberData(nameof(Pools))]
    public void Pooling_fails_whatever_was_used_before(string kind, bool poolFirst)
    {
        UseModel<PoolableDbContext>(services => services.AddDbContext<PoolableDbContext>(o => o.UseNpgsql(NoDatabase)), kind, poolFirst);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.Contains("can't be pooled", Assert.Throws<InvalidOperationException>(() => UseModel<PoolableDbContext>(services =>
                _ = kind == "factory"
                    ? services.AddPooledDbContextFactory<PoolableDbContext>(o => o.UseNpgsql(NoDatabase))
                    : services.AddDbContextPool<PoolableDbContext>(o => o.UseNpgsql(NoDatabase)), kind, poolFirst)).Message);
        }
    }

    [Fact]
    public void Pooling_by_hand_fails()
    {
        using (var other = new PoolableDbContext(Options<PoolableDbContext>()))
            Assert.NotNull(other.Model);
        var factory = new PooledDbContextFactory<HandPooledDbContext>(Options<HandPooledDbContext>());
        Assert.Contains("can't be pooled", Assert.Throws<InvalidOperationException>(() =>
        {
            using var db = factory.CreateDbContext();
            _ = db.Model;
        }).Message);
    }

    private static void UseModel<T>(Action<IServiceCollection> register, string kind, bool registerFirst) where T : DbContext, ITenantDbContext
    {
        var services = new ServiceCollection();
        if (registerFirst) register(services);
        var multiTenant = services.AddMultiTenant();
        _ = kind == "postgres" ? multiTenant.AddPostgreSqlIsolation<T>() : multiTenant.AddEntityFrameworkCore<T>();
        if (!registerFirst) register(services);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        using var db = scope.ServiceProvider.GetService<IDbContextFactory<T>>()?.CreateDbContext() ?? scope.ServiceProvider.GetRequiredService<T>();
        _ = db.Model;
    }

    private static DbContextOptions<T> Options<T>() where T : DbContext
    {
        var options = new DbContextOptionsBuilder<T>();
        options.UseNpgsql(NoDatabase).UseMultiTenant();
        return options.Options;
    }

    private class ForgetfulDbContext(DbContextOptions<ForgetfulDbContext> options) : DbContext(options), ITenantDbContext
    {
        public ITenantContext CurrentTenant { get; } = new TenantContext();
        protected override void OnModelCreating(ModelBuilder b) => b.Entity<JobDue>();
    }

    private class Animal { public Guid Id { get; set; } }
    private class Pet : Animal, ITenantOwned { public Guid TenantId { get; set; } }

    private class HierarchyDbContext(DbContextOptions<HierarchyDbContext> options) : DbContext(options), ITenantDbContext
    {
        public ITenantContext CurrentTenant { get; } = new TenantContext();
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<Animal>();
            b.Entity<Pet>();
            b.ApplyTenantFilters(this);
        }
    }

    private class HandPooledDbContext(DbContextOptions<HandPooledDbContext> options) : DbContext(options), ITenantDbContext
    {
        public ITenantContext CurrentTenant { get; } = new TenantContext();
    }

    public class PoolableDbContext(DbContextOptions<PoolableDbContext> options) : DbContext(options), ITenantDbContext
    {
        public ITenantContext CurrentTenant { get; } = new TenantContext();
    }
}
