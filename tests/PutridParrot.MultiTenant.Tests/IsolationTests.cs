using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PutridParrot.MultiTenant.EntityFrameworkCore;
using PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

namespace PutridParrot.MultiTenant.Tests;

/// <summary>
/// One tenant (mine) tries every way to reach another's (theirs) rows. Each runs with query filters alone and with
/// row-level security as well. Where filters alone aren't enough, the test says so: the README lists those.
/// </summary>
public sealed class IsolationTests(PostgresFixture postgres) : IsolationTestsBase(postgres), IClassFixture<PostgresFixture>;

/// <summary>Every attack again, through a pooler that hands each transaction any connection.</summary>
public sealed class PooledIsolationTests(PooledPostgresFixture postgres) : IsolationTestsBase(postgres), IClassFixture<PooledPostgresFixture>;

public abstract class IsolationTestsBase(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly Guid _mine = Guid.NewGuid();
    private readonly Guid _theirs = Guid.NewGuid();
    private readonly Dictionary<bool, ServiceProvider> _services = new()
    {
        [false] = postgres.CreateServices(rls: false),
        [true] = postgres.CreateServices(rls: true)
    };
    private readonly Dictionary<bool, Guid> _theirOrder = [];

    public async Task InitializeAsync()
    {
        foreach (var rls in new[] { false, true })
        {
            await AddOrderAsync(rls, _mine, "mine");
            _theirOrder[rls] = await AddOrderAsync(rls, _theirs, "theirs");
        }
    }

    public async Task DisposeAsync()
    {
        foreach (var services in _services.Values)
            await services.DisposeAsync();
    }

    // ---------- Reading ----------

    [Theory, InlineData(false), InlineData(true)]
    public Task Queries_return_only_own_rows(bool rls) => AsMe(rls, async db =>
    {
        var theirId = _theirOrder[rls];
        Assert.Equal(["mine"], await db.Orders.Select(o => o.Name).ToListAsync());
        Assert.Equal(1, await db.Orders.CountAsync());
        Assert.Null(await db.Orders.FindAsync(theirId));
        Assert.Null(await db.Orders.FirstOrDefaultAsync(o => o.Id == theirId));
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Includes_and_joins_return_only_own_rows(bool rls) => AsMe(rls, async db =>
    {
        var order = await db.Orders.Include(o => o.Lines).SingleAsync();
        Assert.Equal("mine line", Assert.Single(order.Lines).Text);

        var joined = await db.Lines.Join(db.Orders, l => l.OrderId, o => o.Id, (l, o) => new { l.Text, o.Name }).ToListAsync();
        Assert.Equal("mine", Assert.Single(joined).Name);
    });

    // Row-level security doesn't apply to foreign key checks, so only a key that includes the tenant prevents this.
    [Theory, InlineData(false), InlineData(true)]
    public async Task An_excepted_foreign_key_can_point_at_another_tenants_row_but_Include_hides_it(bool rls)
    {
        await AsMe(rls, async db =>
        {
            db.Add(new Attachment { OrderId = _theirOrder[rls] });
            await db.SaveChangesAsync();
        });
        await AsTenant(rls, _theirs, async db =>
            Assert.Empty((await db.Orders.Include(o => o.Attachments).SingleAsync()).Attachments));
    }

    [Theory, InlineData(false), InlineData(true)]
    public Task FromSql_is_filtered(bool rls) => AsMe(rls, async db =>
        Assert.Equal(["mine"], await db.Orders.FromSql($"SELECT * FROM \"Orders\"").Select(o => o.Name).ToListAsync()));

    [Theory, InlineData(false), InlineData(true)]
    public Task Sql_outside_the_model_is_only_stopped_by_row_level_security(bool rls) => AsMe(rls, async db =>
    {
        var found = await db.Database.SqlQuery<string>($"SELECT \"Name\" AS \"Value\" FROM \"Orders\" WHERE \"Id\" = {_theirOrder[rls]}").ToListAsync();
        Assert.Equal(rls ? [] : ["theirs"], found);
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task IgnoreQueryFilters_is_only_stopped_by_row_level_security(bool rls) => AsMe(rls, async db =>
    {
        var theirId = _theirOrder[rls];
        var found = await db.Orders.IgnoreQueryFilters().Where(o => o.Id == theirId).Select(o => o.Name).ToListAsync();
        Assert.Equal(rls ? [] : ["theirs"], found);
    });

    [Theory, InlineData(false), InlineData(true)]
    public async Task With_no_tenant_queries_return_nothing(bool rls)
    {
        await using var scope = _services[rls].CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        Assert.Empty(await db.Orders.ToListAsync());
        Assert.Equal(rls, await db.Orders.IgnoreQueryFilters().CountAsync() == 0);
    }

    // The model is cached and shared by every context, so the filter must not keep the first one's tenant.
    [Theory, InlineData(false), InlineData(true)]
    public async Task Each_context_filters_by_its_own_tenant(bool rls)
    {
        await AsTenant(rls, _mine, async db => Assert.Equal("mine", (await db.Orders.SingleAsync()).Name));
        await AsTenant(rls, _theirs, async db => Assert.Equal("theirs", (await db.Orders.SingleAsync()).Name));
        await AsTenant(rls, _mine, async db => Assert.Equal("mine", (await db.Orders.SingleAsync()).Name));
    }

    // ---------- Writing ----------

    [Theory, InlineData(false), InlineData(true)]
    public Task New_rows_take_the_current_tenant(bool rls) => AsMe(rls, async db =>
    {
        var order = new Order { Name = "new", Lines = [new OrderLine { Text = "new line" }] };
        db.Add(order);
        await db.SaveChangesAsync();
        Assert.Equal(_mine, order.TenantId);
        Assert.Equal(_mine, order.Lines[0].TenantId);
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Synchronous_saves_are_guarded_too(bool rls) => AsMe(rls, db =>
    {
        var order = new Order { Name = "new" };
        db.Add(order);
        db.SaveChanges();
        Assert.Equal(_mine, order.TenantId);

        db.Add(new Order { Name = "new", TenantId = _theirs });
        Assert.Throws<TenantException>(() => db.SaveChanges());
        return Task.CompletedTask;
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Adding_a_row_for_another_tenant_throws(bool rls) => AsMe(rls, async db =>
    {
        db.Add(new Order { Name = "planted", TenantId = _theirs });
        await Assert.ThrowsAsync<TenantException>(() => db.SaveChangesAsync());
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Giving_a_row_to_another_tenant_throws(bool rls) => AsMe(rls, async db =>
    {
        var note = new SharedNote { Text = "n" };
        db.Add(note);
        await db.SaveChangesAsync();
        note.TenantId = _theirs;
        await Assert.ThrowsAsync<TenantException>(() => db.SaveChangesAsync());
    });

    [Fact]
    public Task Taking_a_row_loaded_without_filters_throws() => AsMe(rls: false, async db =>
    {
        await AsTenant(false, _theirs, async theirs =>
        {
            theirs.Add(new SharedNote { Text = "theirs" });
            await theirs.SaveChangesAsync();
        });
        var note = await db.Notes.IgnoreQueryFilters().SingleAsync(n => n.TenantId == _theirs);
        note.TenantId = _mine; // now looks like mine; only the original value gives it away
        await Assert.ThrowsAsync<TenantException>(() => db.SaveChangesAsync());
    });

    // Nothing in memory shows these rows are another tenant's: only the WHERE clause of the UPDATE or DELETE does.
    [Theory]
    [InlineData(false, EntityState.Modified), InlineData(true, EntityState.Modified)]
    [InlineData(false, EntityState.Deleted), InlineData(true, EntityState.Deleted)]
    public async Task Attaching_another_tenants_row_as_mine_changes_nothing(bool rls, EntityState state)
    {
        await AsTenant(rls, _theirs, async db =>
        {
            db.Add(new JobDue { Id = _theirs, DueAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        });
        await AsMe(rls, async db =>
        {
            db.Entry(new JobDue { Id = _theirs, TenantId = _mine, DueAt = DateTimeOffset.UnixEpoch }).State = state;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
        });
        Assert.Equal(1L, await postgres.ScalarAsOwnerAsync<long>(rls,
            "SELECT count(*) FROM \"Jobs\" WHERE \"Id\" = @id AND \"TenantId\" = @id AND \"DueAt\" > '2000-01-01'", _theirs));
    }

    [Theory, InlineData(false), InlineData(true)]
    public Task A_row_cannot_point_at_another_tenants_row(bool rls) => AsMe(rls, async db =>
    {
        db.Add(new OrderLine { OrderId = _theirOrder[rls], Text = "planted" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync()); // the composite foreign key
    });

    [Theory, InlineData(false), InlineData(true)]
    public async Task Saving_with_no_tenant_throws(bool rls)
    {
        await using var scope = _services[rls].CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        db.Add(new Order { Name = "orphan", TenantId = _mine });
        await Assert.ThrowsAsync<TenantException>(() => db.SaveChangesAsync());
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Bulk_changes_only_touch_own_rows(bool rls)
    {
        await AsMe(rls, async db =>
        {
            Assert.Equal(1, await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.Name, "changed")));
            Assert.Equal(1, await db.Lines.ExecuteDeleteAsync());
            Assert.Equal(1, await db.Orders.ExecuteDeleteAsync());
        });
        await AsTenant(rls, _theirs, async db =>
        {
            Assert.Equal("theirs", (await db.Orders.SingleAsync()).Name);
            Assert.Single(await db.Lines.ToListAsync());
        });
    }

    [Theory, InlineData(false), InlineData(true)]
    public Task Bulk_change_of_tenant_is_only_stopped_by_row_level_security(bool rls) => AsMe(rls, async db =>
    {
        db.Add(new SharedNote { Text = "n" });
        await db.SaveChangesAsync();
        var give = () => db.Notes.ExecuteUpdateAsync(s => s.SetProperty(n => n.TenantId, _theirs));
        if (rls)
            await Assert.ThrowsAsync<PostgresException>(give);
        else
            Assert.Equal(1, await give());
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Raw_sql_changes_are_only_stopped_by_row_level_security(bool rls) => AsMe(rls, async db =>
    {
        var changed = await db.Database.ExecuteSqlAsync($"UPDATE \"Orders\" SET \"Name\" = 'raw' WHERE \"Id\" = {_theirOrder[rls]}");
        Assert.Equal(rls ? 0 : 1, changed);
        if (rls)
        {
            await Assert.ThrowsAsync<PostgresException>(() =>
                db.Database.ExecuteSqlAsync($"INSERT INTO \"Orders\" (\"Id\", \"TenantId\", \"Name\") VALUES ({Guid.NewGuid()}, {_theirs}, 'raw')"));
        }
    });

    // ---------- Working across tenants, deliberately ----------

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_system_scope_reads_and_writes_every_tenant(bool rls)
    {
        var scopes = _services[rls].GetRequiredService<ITenantScopeFactory>();
        await scopes.RunAsSystemAsync("test", async (services, ct) =>
        {
            var db = services.GetRequiredService<ShopDbContext>();
            Assert.Empty(await db.Orders.ToListAsync(ct)); // still has to ask
            var both = await db.Orders.AcrossTenants().Where(o => o.TenantId == _mine || o.TenantId == _theirs).ToListAsync(ct);
            Assert.Equal(2, both.Count);

            both.ForEach(o => o.Name = "by system");
            db.Add(new Order { Name = "by system", TenantId = _mine });
            await db.SaveChangesAsync(ct);

            db.Add(new Order { Name = "whose?" });
            await Assert.ThrowsAsync<TenantException>(() => db.SaveChangesAsync(ct));
        });
        await AsMe(rls, async db => Assert.Equal(2, await db.Orders.CountAsync(o => o.Name == "by system")));
    }

    [Fact]
    public Task A_system_scope_sees_nothing_in_tables_that_do_not_allow_it() =>
        _services[true].GetRequiredService<ITenantScopeFactory>().RunAsSystemAsync("test", async (services, ct) =>
            Assert.Empty(await services.GetRequiredService<ShopDbContext>().Lines.AcrossTenants().ToListAsync(ct)));

    [Theory, InlineData(false), InlineData(true)]
    public Task AcrossTenants_is_refused_outside_a_system_scope(bool rls) => AsMe(rls, db =>
    {
        Assert.Throws<TenantException>(() => db.Orders.AcrossTenants());
        return Task.CompletedTask;
    });

    [Theory, InlineData(false), InlineData(true)]
    public async Task Shared_rows_are_readable_but_not_changeable_by_the_other_tenant(bool rls)
    {
        await AsTenant(rls, _theirs, async db =>
        {
            db.Add(new SharedNote { Text = "for you", SharedWith = _mine });
            db.Add(new SharedNote { Text = "private" });
            await db.SaveChangesAsync();
        });
        await AsMe(rls, async db =>
        {
            var note = await db.Notes.SingleAsync();
            Assert.Equal("for you", note.Text);
            note.Text = "changed";
            await Assert.ThrowsAsync<TenantException>(() => db.SaveChangesAsync());
        });
        await AsTenant(rls, Guid.NewGuid(), async db => Assert.Empty(await db.Notes.ToListAsync()));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Excepted_entities_are_readable_by_all_but_written_only_by_their_tenant(bool rls)
    {
        await AsTenant(rls, _theirs, async db =>
        {
            db.Add(new JobDue());
            await db.SaveChangesAsync();
        });
        await AsMe(rls, async db =>
        {
            db.Remove(await db.Jobs.SingleAsync(j => j.TenantId == _theirs));
            await Assert.ThrowsAsync<TenantException>(() => db.SaveChangesAsync());
        });
    }

    // ---------- Connections ----------

    [Fact]
    public async Task Pooled_connections_never_carry_a_tenant_over()
    {
        await using var services = postgres.CreateServices(rls: true, maxPoolSize: 2);
        var scopes = services.GetRequiredService<ITenantScopeFactory>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 300), new ParallelOptions { MaxDegreeOfParallelism = 12 }, async (i, ct) =>
        {
            // Filters off: what comes back is down to the connection's tenant alone.
            if (i % 3 == 2)
            {
                await using var scope = services.CreateAsyncScope();
                Assert.Empty(await scope.ServiceProvider.GetRequiredService<ShopDbContext>().Orders.IgnoreQueryFilters().ToListAsync(ct));
                return;
            }

            var expected = i % 3 == 0 ? _mine : _theirs;
            var found = await scopes.RunAsync(expected, (sp, token) =>
                sp.GetRequiredService<ShopDbContext>().Orders.IgnoreQueryFilters().Select(o => o.TenantId).ToListAsync(token), ct);
            Assert.Equal([expected], found);
        });
    }

    [Fact]
    public async Task Open_connections_that_take_turns_keep_their_own_tenant()
    {
        var tenants = Enumerable.Range(0, 6).Select(i => i % 2 == 0 ? _mine : _theirs).ToList();
        var scopes = tenants.Select(_ => _services[true].CreateAsyncScope()).ToList();
        var contexts = scopes.Select(scope => scope.ServiceProvider.GetRequiredService<ShopDbContext>()).ToList();
        for (var i = 0; i < contexts.Count; i++)
        {
            contexts[i].CurrentTenant.Set(tenants[i]);
            await contexts[i].Database.OpenConnectionAsync();
        }

        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < contexts.Count; i++)
            {
                Assert.Equal([tenants[i]], await contexts[i].Orders.IgnoreQueryFilters().Select(o => o.TenantId).Distinct().ToListAsync());
                Assert.Equal([tenants[i]], contexts[i].Orders.IgnoreQueryFilters().Select(o => o.TenantId).Distinct().ToList());
                contexts[i].Add(new Order { Name = $"round {round}" });
                _ = round == 0 ? contexts[i].SaveChanges() : await contexts[i].SaveChangesAsync();
            }
        }

        foreach (var scope in scopes)
            await scope.DisposeAsync();
    }

    [Fact]
    public Task Nothing_is_left_on_the_connection() => AsMe(true, async db =>
    {
        await db.Database.OpenConnectionAsync();
        Assert.Single(await db.Orders.ToListAsync());
        db.Add(new Order { Name = "second" });
        await db.SaveChangesAsync();

        await using var command = db.Database.GetDbConnection().CreateCommand(); // not through EF Core
        command.CommandText = "SELECT count(*) FROM \"Orders\"";
        Assert.Equal(0L, await command.ExecuteScalarAsync());

        await using var transaction = await db.Database.BeginTransactionAsync();
        command.Transaction = transaction.GetDbTransaction();
        Assert.Equal(2L, await command.ExecuteScalarAsync());
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Saving_still_notices_a_row_that_has_gone(bool rls) => AsMe(rls, async db =>
    {
        db.AddRange(new Order { Name = "a" }, new Order { Name = "b" }, new Order { Name = "c" });
        Assert.Equal(3, await db.SaveChangesAsync());
        var orders = await db.Orders.Where(o => o.Name != "mine").OrderBy(o => o.Name).ToListAsync();
        await db.Orders.Where(o => o.Name == "c").ExecuteDeleteAsync();
        orders.ForEach(o => o.Name += "!");
        var error = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
        Assert.Equal("c!", ((Order)Assert.Single(error.Entries).Entity).Name);
        db.ChangeTracker.Clear();
        Assert.Equal(["a", "b", "mine"], await db.Orders.Select(o => o.Name).OrderBy(n => n).ToListAsync()); // all or nothing
    });

    [Fact]
    public Task A_transaction_scope_has_the_tenant() => AsMe(true, async db =>
    {
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            db.Add(new Order { Name = "second" });
            await db.SaveChangesAsync();
            scope.Complete();
        }
        Assert.Equal(2, await db.Orders.CountAsync());
    });

    [Fact]
    public async Task UseTenant_reaches_a_transaction_that_is_already_open()
    {
        await using var scope = _services[true].CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        Assert.Empty(await db.Orders.ToListAsync());

        await db.UseTenantAsync(_mine);
        db.Add(new Order { Name = "second" });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        Assert.Equal(2, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task Isolation_can_be_turned_off_again()
    {
        await postgres.ExecuteAsOwnerAsync("rls", "CREATE TABLE \"od\"\"d\" (\"TenantId\" uuid)");
        await postgres.ExecuteAsOwnerAsync("rls", TenantIsolation.EnableSql("od\"d", new() { Schema = "public" }));
        await postgres.ExecuteAsOwnerAsync("rls", TenantIsolation.DisableSql("od\"d", "public"));
        Assert.False(await postgres.ScalarAsOwnerAsync<bool>(true,
            """
            SELECT relrowsecurity OR relforcerowsecurity OR EXISTS (SELECT 1 FROM pg_policy WHERE polrelid = c.oid)
            FROM pg_class c WHERE relname = 'od"d' AND @id IS NOT NULL
            """, _mine));
    }

    // ---------- Helpers ----------

    private Task AsMe(bool rls, Func<ShopDbContext, Task> work) => AsTenant(rls, _mine, work);

    private Task AsTenant(bool rls, Guid tenant, Func<ShopDbContext, Task> work) =>
        _services[rls].GetRequiredService<ITenantScopeFactory>().RunAsync(tenant, (services, _) => work(services.GetRequiredService<ShopDbContext>()));

    private async Task<Guid> AddOrderAsync(bool rls, Guid tenant, string name)
    {
        var order = new Order { Name = name, Lines = [new OrderLine { Text = name + " line" }] };
        await AsTenant(rls, tenant, async db =>
        {
            db.Add(order);
            await db.SaveChangesAsync();
        });
        return order.Id;
    }
}
