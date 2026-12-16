using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using PutridParrot.MultiTenant.EntityFrameworkCore;

namespace PutridParrot.MultiTenant.Tests;

/// <summary>Each kind of relationship, trying to point at another tenant's row in a real database, then used normally.</summary>
public sealed class ForeignKeyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private readonly Guid _mine = Guid.NewGuid();
    private readonly Guid _theirs = Guid.NewGuid();
    private readonly string _database = $"keys_{Guid.NewGuid():N}";
    private Guid _myFolder, _theirFolder, _theirTag;

    public async Task InitializeAsync()
    {
        await postgres.ExecuteAsOwnerAsync("postgres", $"CREATE DATABASE {_database}");
        await using (var db = Open(_mine))
        {
            await db.Database.EnsureCreatedAsync();
            _myFolder = (await AddAsync(db, new Folder { Name = "mine" })).Id;
        }
        await using (var db = Open(_theirs))
        {
            _theirFolder = (await AddAsync(db, new Folder { Name = "theirs" })).Id;
            _theirTag = (await AddAsync(db, new Tag())).Id;
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public Task A_required_key_cannot_cross() => RefusedAsync(new Page { FolderId = _theirFolder });

    [Fact]
    public Task An_optional_key_cannot_cross() => RefusedAsync(new Page { FolderId = _myFolder, ArchiveId = _theirFolder });

    [Fact]
    public Task A_key_to_the_same_table_cannot_cross() => RefusedAsync(new Folder { Name = "child", ParentId = _theirFolder });

    [Fact]
    public Task A_key_that_is_also_the_primary_key_cannot_cross() => RefusedAsync(new Cover { FolderId = _theirFolder });

    [Fact]
    public Task A_key_declared_by_a_derived_entity_cannot_cross() => RefusedAsync(new Photo { FolderId = _myFolder, AlbumId = _theirFolder });

    [Fact]
    public Task A_many_to_many_link_cannot_cross() => RefusedAsync(new FolderTag { FolderId = _myFolder, TagId = _theirTag });

    [Fact]
    public async Task A_key_with_no_property_cannot_cross()
    {
        await using var db = Open(_mine);
        var note = new Note();
        db.Add(note).Property("FolderId").CurrentValue = _theirFolder;
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task An_excepted_entity_can_cross()
    {
        await using var db = Open(_mine);
        await AddAsync(db, new Bookmark { FolderId = _theirFolder });
    }

    [Fact]
    public async Task Navigations_still_work()
    {
        var folder = new Folder
        {
            Name = "parent",
            Cover = new Cover(),
            Pages = [new Page(), new Photo()],
            Notes = [new Note()],
            Tags = [new Tag()]
        };
        folder.Pages[0].Archive = folder;
        await using (var db = Open(_mine))
            await AddAsync(db, folder);

        await using (var db = Open(_mine))
        {
            var found = await db.Set<Folder>().Include(f => f.Cover).Include(f => f.Pages).ThenInclude(p => p.Archive)
                .Include(f => f.Notes).Include(f => f.Tags).SingleAsync(f => f.Id == folder.Id);
            Assert.NotNull(found.Cover);
            Assert.Equal(2, found.Pages.Count);
            Assert.Single(found.Pages, p => p.Archive == found);
            Assert.Single(found.Notes);
            Assert.Single(found.Tags);
            Assert.All(found.Pages, p => Assert.Equal(_mine, p.TenantId));
        }
    }

    [Fact]
    public async Task An_optional_key_can_be_empty_and_cleared()
    {
        Guid pageId, archiveId;
        await using (var db = Open(_mine))
        {
            var archive = await AddAsync(db, new Folder { Name = "archive" });
            var page = await AddAsync(db, new Page { FolderId = _myFolder });
            Assert.Null(page.ArchiveId);
            page.Archive = archive;
            await db.SaveChangesAsync();
            (pageId, archiveId) = (page.Id, archive.Id);
        }

        await using (var db = Open(_mine)) // by the navigation
        {
            var page = await db.Set<Page>().Include(p => p.Archive).SingleAsync(p => p.Id == pageId);
            Assert.Equal(archiveId, page.Archive!.Id);
            page.Archive = null;
            await db.SaveChangesAsync();
            page.ArchiveId = archiveId;
            await db.SaveChangesAsync();
        }

        await using (var db = Open(_mine)) // by deleting what it points at
        {
            var page = await db.Set<Page>().Include(p => p.Archive).SingleAsync(p => p.Id == pageId);
            db.Remove(page.Archive!);
            await db.SaveChangesAsync();
        }

        await using (var db = Open(_mine))
        {
            var page = await db.Set<Page>().SingleAsync(p => p.Id == pageId);
            Assert.Null(page.ArchiveId);
            Assert.Equal(_mine, page.TenantId);
        }
    }

    [Fact]
    public async Task Deleting_still_cascades()
    {
        await using var db = Open(_mine);
        var folder = await AddAsync(db, new Folder { Name = "doomed", Pages = [new Page()] });
        var pageId = folder.Pages[0].Id;
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.Set<Folder>().Where(f => f.Id == folder.Id).ExecuteDeleteAsync());
        Assert.False(await db.Set<Page>().AnyAsync(p => p.Id == pageId));
    }

    [Fact]
    public void Relationships_keep_their_settings()
    {
        using var db = Open(_mine);
        var page = db.Model.FindEntityType(typeof(Page))!;
        var folder = page.GetForeignKeys().Single(k => k.Properties[0].Name == "FolderId");
        var archive = page.GetForeignKeys().Single(k => k.Properties[0].Name == "ArchiveId");
        Assert.Equal((true, DeleteBehavior.Cascade), (folder.IsRequired, folder.DeleteBehavior));
        Assert.Equal((false, DeleteBehavior.ClientSetNull), (archive.IsRequired, archive.DeleteBehavior));
        Assert.Single(db.Model.FindEntityType(typeof(Folder))!.GetKeys(), k => !k.IsPrimaryKey()); // shared, not one each
    }

    [Fact]
    public void SetNull_fails() => Fails("SetNull", b =>
        b.Entity<Page>().HasOne(p => p.Archive).WithMany().HasForeignKey(p => p.ArchiveId).OnDelete(DeleteBehavior.SetNull));

    [Fact]
    public void A_join_table_with_no_tenant_fails() => Fails("join entity that implements ITenantOwned", b =>
        b.Entity<Folder>().HasMany(f => f.Tags).WithMany(t => t.Folders));

    [Theory, InlineData(false), InlineData(true)]
    public void A_key_in_an_owned_type_fails(bool forget) => Fails("Move it to Visit", b =>
    {
        b.Ignore<Page>();
        b.Entity<Folder>().Ignore(f => f.Parent);
        b.Entity<Visit>().OwnsOne(v => v.Place, place => place.HasOne<Folder>().WithMany().HasForeignKey(p => p.FolderId));
    }, forget);

    [Fact]
    public void Matching_the_tenant_with_another_property_fails() => Fails("OtherTenant", b =>
        b.Entity<Note>(note =>
        {
            note.Property<Guid>("OtherTenant");
            note.HasOne<Folder>().WithMany().HasForeignKey("FolderId", "OtherTenant").HasPrincipalKey(f => new { f.Id, f.TenantId });
        }));

    [Fact]
    public void Forgetting_the_call_fails() => Fails("Call modelBuilder.ApplyTenantForeignKeys()", b =>
        b.Entity<Note>().HasOne<Folder>().WithMany(), forget: true);

    [Fact]
    public void Forgetting_the_call_fails_for_a_join_table_too() => Fails("join entity that implements ITenantOwned", b =>
    {
        b.Ignore<Page>();
        b.Entity<Folder>().Ignore(f => f.Parent);
        b.Entity<Folder>().HasMany(f => f.Tags).WithMany(t => t.Folders);
    }, forget: true);

    [Fact]
    public void An_unknown_exception_fails() =>
        Assert.Throws<ArgumentException>(() => new ModelBuilder().ApplyTenantForeignKeys(except: typeof(Page)));

    // ---------- Helpers ----------

    private async Task RefusedAsync(object entity)
    {
        await using var db = Open(_mine);
        db.Add(entity);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("23503", Assert.IsType<Npgsql.PostgresException>(error.InnerException).SqlState); // foreign key violation
    }

    private static async Task<T> AddAsync<T>(DbContext db, T entity) where T : class
    {
        db.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    private static void Fails(string message, Action<ModelBuilder> configure, bool forget = false)
    {
        var options = new DbContextOptionsBuilder<BrokenDbContext>();
        options.UseNpgsql("Host=unused").EnableServiceProviderCaching(false).UseMultiTenant();
        using var db = new BrokenDbContext(options.Options, configure, forget);
        Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => db.Model).Message);
    }

    private KeysDbContext Open(Guid tenantId)
    {
        var tenant = new TenantContext();
        tenant.Set(tenantId);
        var options = new DbContextOptionsBuilder<KeysDbContext>();
        options.UseNpgsql(postgres.OwnerConnectionString(_database)).UseMultiTenant();
        return new KeysDbContext(options.Options, tenant);
    }

    private class Folder : TenantEntity
    {
        public required string Name { get; set; }
        public Guid? ParentId { get; set; }
        public Folder? Parent { get; set; }
        public Cover? Cover { get; set; }
        public List<Page> Pages { get; set; } = [];
        public List<Note> Notes { get; set; } = [];
        public List<Tag> Tags { get; set; } = [];
    }

    private class Page : TenantEntity
    {
        public Guid FolderId { get; set; }
        public Guid? ArchiveId { get; set; }
        public Folder? Archive { get; set; }
    }

    private class Photo : Page
    {
        public Guid? AlbumId { get; set; }
        public Folder? Album { get; set; }
    }

    private class Note : TenantEntity;

    private class Visit : TenantEntity
    {
        public Place? Place { get; set; }
    }

    private class Place
    {
        public Guid FolderId { get; set; }
    }

    private class Cover : ITenantOwned
    {
        public Guid FolderId { get; set; }
        public Guid TenantId { get; set; }
    }

    private class Tag : TenantEntity
    {
        public List<Folder> Folders { get; set; } = [];
    }

    private class FolderTag : ITenantOwned
    {
        public Guid FolderId { get; set; }
        public Guid TagId { get; set; }
        public Guid TenantId { get; set; }
    }

    private class Bookmark : TenantEntity
    {
        public Guid FolderId { get; set; }
    }

    private static void Configure(ModelBuilder b)
    {
        b.Entity<Folder>(folder =>
        {
            folder.HasMany(f => f.Pages).WithOne().HasForeignKey(p => p.FolderId);
            folder.HasMany(f => f.Notes).WithOne().IsRequired(); // the foreign key is a shadow property
            folder.HasMany(f => f.Tags).WithMany(t => t.Folders).UsingEntity<FolderTag>();
        });
        b.Entity<Page>().HasOne(p => p.Archive).WithMany().HasForeignKey(p => p.ArchiveId);
        b.Entity<Photo>().HasOne(p => p.Album).WithMany().HasForeignKey(p => p.AlbumId);
        b.Entity<Cover>().HasKey(c => c.FolderId);
        b.Entity<Bookmark>().HasOne<Folder>().WithMany().HasForeignKey(m => m.FolderId);
    }

    private class KeysDbContext(DbContextOptions<KeysDbContext> options, ITenantContext tenant) : DbContext(options), ITenantDbContext
    {
        public ITenantContext CurrentTenant => tenant;

        protected override void OnModelCreating(ModelBuilder b)
        {
            Configure(b);
            b.ApplyTenantFilters(this);
            b.ApplyTenantForeignKeys(except: typeof(Bookmark));
        }
    }

    private class BrokenDbContext(DbContextOptions<BrokenDbContext> options, Action<ModelBuilder> configure, bool forget)
        : DbContext(options), ITenantDbContext
    {
        public ITenantContext CurrentTenant { get; } = new TenantContext();

        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<Folder>().Ignore(f => f.Pages).Ignore(f => f.Notes).Ignore(f => f.Cover).Ignore(f => f.Tags);
            b.Entity<Tag>().Ignore(t => t.Folders);
            configure(b);
            b.ApplyTenantFilters(this);
            if (!forget)
                b.ApplyTenantForeignKeys();
        }
    }
}
