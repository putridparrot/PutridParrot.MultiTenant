using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PersonalSpace;
using PutridParrot.MultiTenant;
using PutridParrot.MultiTenant.AspNetCore;
using PutridParrot.MultiTenant.EntityFrameworkCore.PostgreSQL;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<SpaceDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<IConfiguration>().GetConnectionString("App")));
builder.Services.AddIdentityApiEndpoints<User>()
    .AddEntityFrameworkStores<SpaceDbContext>()
    .AddClaimsPrincipalFactory<SpaceClaims>();
builder.Services.AddAuthorization();

// The tenant comes from a claim in the user's signed token, so there is nothing for a caller to forge.
builder.Services.AddMultiTenant(t => t.ResolveFromClaim(SpaceClaims.SpaceId))
    .AddPostgreSqlIsolation<SpaceDbContext>();

builder.Services.AddSingleton<ReminderJob>();
builder.Services.AddHostedService(services => services.GetRequiredService<ReminderJob>());

var app = builder.Build();

// Migrations run as the schema's owner; requests run as "app", which row-level security applies to.
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<SpaceDbContext>();
    db.Database.SetConnectionString(app.Configuration.GetConnectionString("Owner"));
    await db.Database.MigrateAsync();
    await db.Database.ExecuteSqlAsync($"GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO app; GRANT USAGE ON ALL SEQUENCES IN SCHEMA public TO app");
}

app.UseAuthentication();
app.UseMultiTenant();
app.UseAuthorization();

app.MapGroup("/account").MapIdentityApi<User>();

// Creates the user and their first entry together: the tenant doesn't exist until part-way through the transaction.
app.MapPost("/signup", async (SignUp request, UserManager<User> users, SpaceDbContext db, CancellationToken ct) =>
{
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    var user = new User { UserName = request.Email, Email = request.Email };
    var created = await users.CreateAsync(user, request.Password);
    if (!created.Succeeded)
        return Results.ValidationProblem(created.Errors.ToDictionary(e => e.Code, e => new[] { e.Description }));

    await db.UseTenantAsync(user.SpaceId, ct);
    db.Add(new DiaryEntry { Text = "Welcome" });
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
    return Results.Ok(new { user.SpaceId });
});

var space = app.MapGroup("").RequireTenant();

space.MapGet("/entries", (SpaceDbContext db) => db.Entries.OrderBy(e => e.CreatedAt).Select(e => e.Text).ToListAsync());

space.MapPost("/entries", async (NewText request, SpaceDbContext db) =>
{
    db.Add(new DiaryEntry { Text = request.Text });
    await db.SaveChangesAsync();
});

space.MapPost("/reminders", async (NewReminder request, SpaceDbContext db) =>
{
    var reminder = new Reminder { Text = request.Text };
    db.Add(reminder);
    db.Add(new ReminderDue { ReminderId = reminder.Id, DueAt = request.DueAt.ToUniversalTime() });
    await db.SaveChangesAsync();
});

space.MapPost("/shares/{spaceId:guid}", async (Guid spaceId, SpaceDbContext db) =>
{
    db.Add(new DiaryShare { SharedWith = spaceId });
    await db.SaveChangesAsync();
});

// Reading someone else's diary: check the share as yourself, then read as them in a scope of its own.
space.MapGet("/shared/{ownerId:guid}/entries", async (Guid ownerId, SpaceDbContext db, ITenantContext me, ITenantScopeFactory scopes, CancellationToken cancellationToken) =>
{
    if (!await db.Shares.AnyAsync(s => s.TenantId == ownerId && s.SharedWith == me.TenantId, cancellationToken))
        return Results.NotFound();

    return Results.Ok(await scopes.RunAsync(ownerId, (services, ct) =>
        services.GetRequiredService<SpaceDbContext>().Entries.OrderBy(e => e.CreatedAt).Select(e => e.Text).ToListAsync(ct), cancellationToken));
});

app.Run();

record SignUp(string Email, string Password);
record NewText(string Text);
record NewReminder(string Text, DateTimeOffset DueAt);

/// <summary>Puts the user's space in their token.</summary>
class SpaceClaims(UserManager<User> users, IOptions<IdentityOptions> options) : UserClaimsPrincipalFactory<User>(users, options)
{
    public const string SpaceId = "space_id";

    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(User user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(SpaceId, user.SpaceId.ToString()));
        return identity;
    }
}
