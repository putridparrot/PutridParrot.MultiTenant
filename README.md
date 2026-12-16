# PutridParrot.MultiTenant

Keeps tenants apart in .NET apps that share one database: finds each request's tenant, filters queries to it, checks every save, and can have Postgres enforce the same rule.

Early alpha, for .NET 10 and .NET 11. Not yet published to NuGet.

| Package | What it adds |
|---|---|
| `PutridParrot.MultiTenant` | The current tenant, scopes for background work, and caches kept separate per tenant |
| `PutridParrot.MultiTenant.AspNetCore` | Finds the tenant of a request, and rate limits and output caching per tenant |
| `PutridParrot.MultiTenant.EntityFrameworkCore` | Query filters, a save guard, and foreign keys that stay within a tenant |
| `PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL` | Postgres row-level security: [features and setup](#postgresql) |

Only the last package knows about Postgres. The others don't depend on any one database, so another relational EF Core provider should work, without the row-level security layer. Only Postgres is tested.

## Getting started

Mark what belongs to a tenant, with the base class or by implementing `ITenantOwned`:

```csharp
public class Product : TenantEntity
{
    public required string Name { get; set; }
}
```

Give your context the tenant and apply the filters and foreign keys:

```csharp
public class ShopDbContext(DbContextOptions<ShopDbContext> options, ITenantContext tenant)
    : DbContext(options), ITenantDbContext
{
    public ITenantContext CurrentTenant => tenant;
    public DbSet<Product> Products => Set<Product>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        // your own configuration first
        b.ApplyTenantFilters(this);
        b.ApplyTenantForeignKeys();
    }
}
```

Register it:

```csharp
builder.Services.AddDbContext<ShopDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.AddMultiTenant(t => t.ResolveFromClaim("tenant_id"))
    .AddPostgreSqlIsolation<ShopDbContext>(); // or AddEntityFrameworkCore<ShopDbContext>() for filters only

app.UseAuthentication();
app.UseMultiTenant();
app.UseAuthorization();

app.MapGet("/products", (ShopDbContext db) => db.Products.ToListAsync()).RequireTenant();
```

Queries now return only the current tenant's products, and new ones are given its id. With no tenant, queries return nothing and saves throw.

## Finding the tenant

Resolvers run in the order you add them: `ResolveFromClaim`, `ResolveFromRoute`, `ResolveFromSubdomain`, `ResolveFromHeader`, or your own with `ResolveWith`.

A claim in a signed token is trusted, unless you [ask for it to be checked](#when-someone-is-removed-from-a-tenant). Anything else is text the caller chose, so you must say who may use which tenant:

```csharp
builder.Services.AddMultiTenant(t => t
    .ResolveFromRoute("workspace")
    .ValidateAccessWith<MembershipCheck>()); // returns the tenant's id, or null to refuse
```

A signed-in user who names a tenant they can't have gets 403, the same whether or not it exists. An anonymous visitor carries on without a tenant, so sign-in pages still work.

### When someone is removed from a tenant

A trusted claim is believed until the token or cookie it is in expires, so someone you remove keeps their access until then. If that is too long, have every request checked:

```csharp
builder.Services.AddMultiTenant(t => t
    .ResolveFromClaim("tenant_id", checkAccess: true)
    .ValidateAccessWith<MembershipCheck>());

class MembershipCheck(AccountsDbContext db) : ITenantAccessValidator
{
    public async ValueTask<Guid?> ValidateAsync(HttpContext http, string identifier, CancellationToken ct)
    {
        var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(identifier, out var id)
            && await db.Memberships.AnyAsync(m => m.UserId == userId && m.WorkspaceId == id, ct) ? id : null;
    }
}
```

- This is also the place to refuse a suspended tenant.
- There is no tenant yet when it runs, so the membership table can't be tenant-owned.
- It adds a query to every request. If you cache the answer, removal takes as long as the cache does.
- A refused user gets 403 everywhere after `UseMultiTenant`, signing out included. Handle sign-out before it.
- It runs once per request, so a connection that stays open, such as a WebSocket, isn't checked again.

## Background jobs and work across tenants

```csharp
await scopes.RunAsync(tenantId, async (services, ct) =>
{
    var db = services.GetRequiredService<ShopDbContext>(); // works for tenantId
});

await scopes.RunAsSystemAsync("nightly totals", async (services, ct) =>
{
    var db = services.GetRequiredService<ShopDbContext>();
    var count = await db.Products.AcrossTenants().CountAsync(ct);
});
```

Inject `ITenantScopeFactory`. Each call gets its own scope, so use the services it passes you. `AcrossTenants()` throws outside a system scope, and the reason is logged.

## Caching per tenant

A cache key without the tenant in it can serve one tenant's data to another. Inject `TenantHybridCache`, `TenantDistributedCache` or `TenantMemoryCache` in place of `HybridCache`, `IDistributedCache` or `IMemoryCache`:

```csharp
app.MapGet("/products", (TenantHybridCache cache, ShopDbContext db, CancellationToken ct) =>
    cache.GetOrCreateAsync("products", async token => await db.Products.ToListAsync(token), cancellationToken: ct))
    .RequireTenant();
```

- They work like the originals, on top of the cache your app already registers, with the tenant added to each key. `AddMultiTenant` registers them.
- With no tenant, or in a system scope, they throw. Keep what tenants share in the ordinary cache.
- `TenantHybridCache` keeps tags separate too. `RemoveByTagAsync("*")` clears the current tenant's entries only.
- Nothing stops code from putting tenants' data in the ordinary caches. If users of one tenant see different data, put the user in the key yourself.

For output caching, add `VaryByTenant` to each policy that caches tenants' pages, and put `UseOutputCache` after `UseMultiTenant`:

```csharp
builder.Services.AddOutputCache(o => o.AddPolicy("catalogue", p => p.VaryByTenant().Expire(TimeSpan.FromMinutes(1))));
```

## Rate limits per tenant

Give each tenant an allowance of its own, so a busy one can't use up another's:

```csharp
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429; // ASP.NET Core's default is 503
    o.AddTenantPolicy("api",
        limitFor: (http, tenantId) => http.User.HasClaim("plan", "pro")
            ? new(1000, TimeSpan.FromMinutes(1))
            : new(100, TimeSpan.FromMinutes(1)) { Burst = 200 },
        withoutTenant: new(20, TimeSpan.FromMinutes(1))); // per IP address
});

app.UseMultiTenant();
app.UseRateLimiter(); // after UseMultiTenant, or requests throw

app.MapGet("/products", (ShopDbContext db) => db.Products.ToListAsync()).RequireRateLimiting("api");
```

`limitFor` runs on every request, so don't query the database in it. Allowances are kept in memory, so each instance of the app counts separately. Behind a proxy, use `UseForwardedHeaders`, or all requests without a tenant share the proxy's address.

## What is and isn't covered

The test suite tries each of these as one tenant attacking another:

| Attempt | Filters and guard | With row-level security |
|---|---|---|
| LINQ, `Find`, `Include`, joins, `FromSql` | Stopped | Stopped |
| Adding, changing or deleting another tenant's row | Stopped | Stopped |
| `ExecuteUpdate` / `ExecuteDelete` on others' rows | Stopped | Stopped |
| `ExecuteUpdate` that changes `TenantId` itself | **Not stopped** | Stopped |
| `IgnoreQueryFilters()` | **Not stopped** | Stopped |
| `SqlQuery`, `ExecuteSql` | **Not stopped** | Stopped |
| A foreign key pointing at another tenant's row | Stopped | Stopped |

For the last one, `ApplyTenantForeignKeys` adds `TenantId` to every foreign key between tenant-owned entities, as Postgres doesn't apply row-level security to foreign key checks:

- It changes the schema: those foreign keys gain a column, and the tables they point at gain a unique constraint. The migration fails if a row already points at another tenant's.
- Pass an entity as `except:` if its foreign keys are meant to cross tenants.
- A many-to-many join needs an entity of its own that is tenant-owned, and `DeleteBehavior.SetNull` must become `ClientSetNull`. Both throw otherwise.
- Not checked: columns that hold another row's id without a foreign key, and foreign keys from entities that aren't tenant-owned.

Files and queues aren't covered yet: put the tenant in those names yourself. For caches, see [Caching per tenant](#caching-per-tenant).

## PostgreSQL

`PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL` has Postgres itself keep tenants apart, with row-level security. It still applies when code gets past the EF Core filters, as raw SQL and `IgnoreQueryFilters()` do.

| Feature | What it does |
|---|---|
| `AddPostgreSqlIsolation<TContext>()` | Tells Postgres the current tenant with every command, and checks the app's role and tables at startup |
| `EnableTenantIsolation`, `DisableTenantIsolation` | Add or remove a table's policies in a migration |
| `TenantIsolation.EnableSql`, `DisableSql` | The same as SQL, if you don't use EF Core migrations |
| `db.UseTenantAsync(tenantId)` | Sets the tenant part-way through a transaction, such as when signing up a new one |

**1. Connect as an ordinary role.** Superusers and `BYPASSRLS` roles skip every policy, so keep those for migrations:

```sql
CREATE ROLE app LOGIN PASSWORD '...' NOSUPERUSER NOBYPASSRLS;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO app; -- again after adding tables
```

The app checks its role as it starts, and stops if it's the wrong kind. The database must be reachable then. `AddPostgreSqlIsolation<ShopDbContext>(checkRole: false)` turns the check off.

**2. Turn on isolation** in the migration that creates each table. The app won't start if a table that holds tenants' rows is missing it, or if the app can use a view that gets past it:

```csharp
migrationBuilder.EnableTenantIsolation("Products");
migrationBuilder.EnableTenantIsolation("Invoices", o => o.AllowSystem = true);
```

Without `AllowSystem`, a system scope sees nothing in that table. `SharedWithColumn` and `ReadableByAll` cover rows shared with one other tenant or readable by everyone.

To leave a table unprotected on purpose, use `AddPostgreSqlIsolation<ShopDbContext>(except: typeof(Product))`. The check looks at whether row-level security is on, not at what policies you write yourself. It skips tables that don't exist yet, so run migrations before the app starts.

Create views over tenant tables `WITH (security_invoker = true)` (Postgres 15 or later). Other views read as their owner, so one made by a superuser shows every tenant's rows. A materialized view is a copy that can't be protected: revoke the app's access, or map an entity to it and pass that as `except:`. `SECURITY DEFINER` functions have the same risk, and aren't checked.

**Connection poolers.** The tenant is set for one transaction at a time and never left on a connection, so a pooler in transaction mode can share connections between requests. The isolation tests also run through PgBouncer in that mode. This has some effects:

- Every save runs in a transaction, even a single row.
- Commands you send yourself on the context's connection, with Dapper for example, see no rows unless they run in a transaction started with `db.Database.BeginTransactionAsync()`.
- Statements that can't run in a transaction, such as `VACUUM`, fail through `ExecuteSql`. They still work in migrations.

Row-level security protects against mistakes in your code, not against SQL injection: injected SQL could change the tenant setting itself.

## Good to know

- `TenantId` is a `Guid`, and becomes a concurrency token: that is what stops an update through a made-up entity carrying another row's id. Such a save throws `DbUpdateConcurrencyException`.
- If your `SaveChanges` override reads `TenantId`, for an audit trail say, call `ChangeTracker.EnforceTenant(CurrentTenant)` first.
- To give an entity a filter of its own, declare one named `TenantFilter.Name` before `ApplyTenantFilters`. To let every tenant read an entity, pass it as `except:`.
- Forgetting `ApplyTenantFilters`, having a foreign key that could cross tenants, or using `AddDbContextPool`, throws when the context is first used.
- Table-per-type inheritance hasn't been tested.

## Samples

- [PersonalSpace](https://github.com/putridparrot/PutridParrot.MultiTenant/tree/main/samples/PersonalSpace): every user is a tenant, with shared diaries and a reminder job.
- [TeamWorkspace](https://github.com/putridparrot/PutridParrot.MultiTenant/tree/main/samples/TeamWorkspace): the tenant is in the URL, with members, an audit trail and a job across workspaces.

```
docker compose -f samples/compose.yaml up -d
dotnet run --project samples/PersonalSpace
```

## Building

`dotnet test` needs Docker, and the .NET 10 and 11 runtimes.

## Security

Please report a way past the isolation [privately](https://github.com/putridparrot/PutridParrot.MultiTenant/security/policy), not in a public issue.
