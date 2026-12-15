using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PutridParrot.MultiTenant;
using PutridParrot.MultiTenant.AspNetCore;
using PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;
using TeamWorkspace;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddDbContext<WorkspaceDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<IConfiguration>().GetConnectionString("App")));
builder.Services.AddIdentityApiEndpoints<IdentityUser>().AddEntityFrameworkStores<WorkspaceDbContext>();
builder.Services.AddAuthorization();

// The tenant is in the URL, where anyone can type any name, so membership is checked on every request.
builder.Services.AddMultiTenant(t => t.ResolveFromRoute("workspace").ValidateAccessWith<MembershipCheck>())
    .AddPostgreSqlIsolation<WorkspaceDbContext>();

builder.Services.AddSingleton<ArchiveJob>();
builder.Services.AddHostedService(services => services.GetRequiredService<ArchiveJob>());

var app = builder.Build();

// Migrations run as the schema's owner; requests run as "app", which row-level security applies to.
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
    db.Database.SetConnectionString(app.Configuration.GetConnectionString("Owner"));
    await db.Database.MigrateAsync();
    await db.Database.ExecuteSqlAsync($"GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO app; GRANT USAGE ON ALL SEQUENCES IN SCHEMA public TO app");
}

app.UseAuthentication();
app.UseMultiTenant();
app.UseAuthorization();

app.MapGroup("/account").MapIdentityApi<IdentityUser>();

app.MapPost("/workspaces", async (NewWorkspace request, ClaimsPrincipal user, WorkspaceDbContext db) =>
{
    var workspace = new Workspace { Key = request.Key };
    db.Add(workspace);
    db.Add(new Membership { Workspace = workspace, UserId = user.FindFirstValue(ClaimTypes.NameIdentifier)! });
    await db.SaveChangesAsync();
    return new { workspace.Id };
}).RequireAuthorization();

var workspace = app.MapGroup("/w/{workspace}").RequireTenant();

workspace.MapGet("/projects", (WorkspaceDbContext db) =>
    db.Projects.Where(p => !p.Archived).OrderBy(p => p.Name).Select(p => p.Name).ToListAsync());

workspace.MapPost("/projects", async (NewProject request, WorkspaceDbContext db) =>
{
    db.Add(new Project { Name = request.Name, LastActivity = (request.LastActivity ?? DateTimeOffset.UtcNow).ToUniversalTime() });
    await db.SaveChangesAsync();
});

workspace.MapGet("/audit", (WorkspaceDbContext db) =>
    db.Audit.OrderBy(a => a.At).Select(a => $"{a.By} {a.Action} {a.EntityType}").ToListAsync());

app.Run();

record NewWorkspace(string Key);
record NewProject(string Name, DateTimeOffset? LastActivity);

/// <summary>Allows a workspace only to its members.</summary>
class MembershipCheck(WorkspaceDbContext db) : ITenantAccessValidator
{
    public async ValueTask<Guid?> ValidateAsync(HttpContext http, string identifier, CancellationToken cancellationToken)
    {
        var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
        return await db.Memberships
            .Where(m => m.UserId == userId && m.Workspace.Key == identifier)
            .Select(m => (Guid?)m.WorkspaceId)
            .SingleOrDefaultAsync(cancellationToken);
    }
}
