using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace PutridParrot.MultiTenant.EntityFrameworkCore;

/// <summary>Foreign keys that can't point at another tenant's row.</summary>
public static class TenantForeignKeys
{
    internal const string MayCrossAnnotation = "PutridParrot.MultiTenant:MayCrossTenants";

    /// <summary>
    /// Adds <c>TenantId</c> to every foreign key between two <see cref="ITenantOwned"/> entities, so the database
    /// refuses a row that points at another tenant's. Neither query filters nor row-level security do that. Call it at
    /// the end of <c>OnModelCreating</c>. A multi-tenant context that has such a key without the tenant fails when first used.
    /// </summary>
    /// <remarks>
    /// This changes the schema: the foreign keys gain a column, and the tables they point at a unique constraint. On an
    /// existing database the migration fails if a row already points at another tenant's.
    /// </remarks>
    /// <param name="modelBuilder">The model builder.</param>
    /// <param name="except">Tenant-owned entities whose own foreign keys are left alone, because they may point at another tenant's rows.</param>
    /// <exception cref="InvalidOperationException">A relationship can't be given the tenant. The message says what to change.</exception>
    public static void ApplyTenantForeignKeys(this ModelBuilder modelBuilder, params Type[] except)
    {
        var entities = modelBuilder.Model.GetEntityTypes().ToList();
        if (except.FirstOrDefault(type => !entities.Any(entity => entity.ClrType == type && IsTenantOwned(entity))) is { } unknown)
            throw new ArgumentException($"{unknown.Name} isn't a tenant-owned entity in this model.", nameof(except));

        foreach (var entity in entities.Where(entity => except.Contains(entity.ClrType)))
            entity.SetAnnotation(MayCrossAnnotation, true);

        foreach (var foreignKey in entities.SelectMany(entity => entity.GetDeclaredForeignKeys()).Where(CanCross).ToList())
            AddTenant(foreignKey);

        RefuseOwned(modelBuilder.Model);
        RefuseJoins(modelBuilder.Model);
    }

    /// <summary>Fails if a relationship could link two tenants' rows, and nothing says that it may.</summary>
    internal static void Check(IReadOnlyModel model)
    {
        if (model.GetEntityTypes().SelectMany(entity => entity.GetDeclaredForeignKeys()).FirstOrDefault(CanCross) is { } foreignKey)
        {
            var dependent = foreignKey.DeclaringEntityType.ClrType.Name;
            throw new InvalidOperationException(
                $"The foreign key from {dependent} to {foreignKey.PrincipalEntityType.ClrType.Name} doesn't include the tenant, so it can point at another tenant's row. " +
                $"Call modelBuilder.ApplyTenantForeignKeys() at the end of OnModelCreating, with except: typeof({dependent}) if it is meant to.");
        }
        RefuseOwned(model);
        RefuseJoins(model);
    }

    private static bool CanCross(IReadOnlyForeignKey foreignKey) =>
        IsTenantOwned(foreignKey.DeclaringEntityType) && IsTenantOwned(foreignKey.PrincipalEntityType)
        && !MayCross(foreignKey.DeclaringEntityType)
        && !foreignKey.Properties.Zip(foreignKey.PrincipalKey.Properties).Any(pair =>
            pair.First.Name == nameof(ITenantOwned.TenantId) && pair.Second.Name == nameof(ITenantOwned.TenantId));

    private static bool MayCross(IReadOnlyEntityType entity) => entity.FindAnnotation(MayCrossAnnotation) is not null;

    private static bool IsTenantOwned(IReadOnlyEntityType entity) => typeof(ITenantOwned).IsAssignableFrom(entity.ClrType) && !entity.IsOwned();

    private static void AddTenant(IMutableForeignKey foreignKey)
    {
        var dependent = foreignKey.DeclaringEntityType;
        var principal = foreignKey.PrincipalEntityType;
        var name = $"The foreign key from {dependent.ClrType.Name} to {principal.ClrType.Name}";
        var dependentTenant = TenantId(dependent);
        var principalTenant = TenantId(principal);

        var position = foreignKey.PrincipalKey.Properties.ToList().IndexOf(principalTenant);
        if (position >= 0)
        {
            throw new InvalidOperationException(
                $"{name} matches the tenant with {foreignKey.Properties[position].Name} instead of TenantId, so it can point at another tenant's row. Use TenantId in HasForeignKey.");
        }

        if (foreignKey.DeleteBehavior == DeleteBehavior.SetNull)
        {
            throw new InvalidOperationException(
                $"{name} uses DeleteBehavior.SetNull, which would make the database clear TenantId too. Use DeleteBehavior.ClientSetNull, or leave {dependent.ClrType.Name} out with except:.");
        }

        var required = foreignKey.IsRequired;
        var deleteBehavior = foreignKey.DeleteBehavior;
        var keyOwner = foreignKey.PrincipalKey.DeclaringEntityType;
        IMutableProperty[] keyProperties = [.. foreignKey.PrincipalKey.Properties, principalTenant];
        var key = keyOwner.FindKey(keyProperties) ?? keyOwner.AddKey(keyProperties);

        foreignKey.SetProperties([.. foreignKey.Properties, dependentTenant], key);
        foreignKey.IsRequired = required;
        foreignKey.DeleteBehavior = deleteBehavior;
    }

    private static IMutableProperty TenantId(IMutableEntityType entity) =>
        entity.FindProperty(nameof(ITenantOwned.TenantId))
        ?? throw new InvalidOperationException($"{entity.ClrType.Name}.TenantId must be mapped to a column.");

    // An owned type, such as an address, has no TenantId of its own to put in a foreign key.
    private static void RefuseOwned(IReadOnlyModel model)
    {
        foreach (var foreignKey in model.GetEntityTypes().Where(entity => entity.IsOwned()).SelectMany(entity => entity.GetDeclaredForeignKeys()))
        {
            if (foreignKey.IsOwnership || !IsTenantOwned(foreignKey.PrincipalEntityType))
                continue;

            var owner = foreignKey.DeclaringEntityType;
            while (owner.FindOwnership() is { } ownership)
                owner = ownership.PrincipalEntityType;

            if (IsTenantOwned(owner) && !MayCross(owner))
            {
                throw new InvalidOperationException(
                    $"The foreign key from {foreignKey.DeclaringEntityType.ClrType.Name} to {foreignKey.PrincipalEntityType.ClrType.Name} is in an owned type, which has no tenant, so it can point at another tenant's row. " +
                    $"Move it to {owner.ClrType.Name}.");
            }
        }
    }

    // A many-to-many join table that has no tenant could link two tenants' rows.
    private static void RefuseJoins(IReadOnlyModel model)
    {
        var link = model.GetEntityTypes().SelectMany(entity => entity.GetDeclaredSkipNavigations()).FirstOrDefault(navigation =>
            navigation.JoinEntityType is { } join && !IsTenantOwned(join)
            && IsTenantOwned(navigation.DeclaringEntityType) && IsTenantOwned(navigation.TargetEntityType)
            && !MayCross(navigation.DeclaringEntityType) && !MayCross(navigation.TargetEntityType));
        if (link is not null)
        {
            throw new InvalidOperationException(
                $"The many-to-many relationship between {link.DeclaringEntityType.ClrType.Name} and {link.TargetEntityType.ClrType.Name} has a join table with no tenant, so it could link two tenants' rows. " +
                "Give it a join entity that implements ITenantOwned, with UsingEntity<T>().");
        }
    }
}
