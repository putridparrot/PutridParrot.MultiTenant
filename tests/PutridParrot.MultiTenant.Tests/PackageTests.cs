using System.Reflection;
using PutridParrot.MultiTenant.AspNetCore;
using PutridParrot.MultiTenant.EntityFrameworkCore;

namespace PutridParrot.MultiTenant.Tests;

/// <summary>Keeps what is specific to one database in that database's own package, so an app can use another.</summary>
public sealed class PackageTests
{
    [Fact]
    public void Core_and_AspNetCore_know_nothing_of_databases()
    {
        AssertNoReference(typeof(ITenantContext).Assembly, "EntityFrameworkCore", "Npgsql", "PostgreSQL");
        AssertNoReference(typeof(TenantRateLimit).Assembly, "EntityFrameworkCore", "Npgsql", "PostgreSQL");
    }

    [Fact]
    public void EntityFrameworkCore_is_not_tied_to_a_provider() =>
        AssertNoReference(typeof(ITenantDbContext).Assembly, "Npgsql", "PostgreSQL", "SqlServer", "Sqlite");

    private static void AssertNoReference(Assembly assembly, params string[] names) =>
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference =>
            names.Any(name => reference.Name!.Contains(name, StringComparison.OrdinalIgnoreCase)));
}
