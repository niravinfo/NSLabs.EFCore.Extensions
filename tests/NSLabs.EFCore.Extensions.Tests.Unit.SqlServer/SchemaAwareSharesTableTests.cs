using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// Review item 12: SharesTableWith compared table names only, so an owned entity
// mapped to a same-named table in a different schema was misclassified as a
// flattened (same-table) member. Schema must participate in the comparison.
public class SchemaAwareSharesTableTests
{
    public sealed class SchemaOwner
    {
        public int Id { get; set; }

        public SchemaOwned? Owned { get; set; }
    }

    public sealed class SchemaOwned
    {
        public string? Value { get; set; }
    }

    public sealed class SameSchemaOwner
    {
        public int Id { get; set; }

        public SchemaOwned? Owned { get; set; }
    }

    private sealed class SchemaContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder.UseSqlServer("Server=none;");

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SchemaOwner>(e =>
            {
                e.ToTable("Shared", "dbo");
                e.OwnsOne(x => x.Owned, b => b.ToTable("Shared", "other_schema"));
            });

            modelBuilder.Entity<SameSchemaOwner>(e =>
            {
                e.ToTable("SharedToo", "dbo");
                e.OwnsOne(x => x.Owned, b => b.ToTable("SharedToo", "dbo"));
            });
        }
    }

    [Fact]
    public void SharesTableWith_distinguishes_schema_for_same_table_name()
    {
        using var context = new SchemaContext();
        var owner = context.Model.FindEntityType(typeof(SchemaOwner))!;
        var sameSchemaOwner = context.Model.FindEntityType(typeof(SameSchemaOwner))!;
        // EF creates one owned entity-type instance per owner navigation, so the
        // targets come from the navigations, not from FindEntityType(SchemaOwned).
        var crossSchemaOwned = owner.FindNavigation(nameof(SchemaOwner.Owned))!.TargetEntityType;
        var sameSchemaOwned = sameSchemaOwner.FindNavigation(nameof(SameSchemaOwner.Owned))!.TargetEntityType;

        Assert.False(EntityMemberResolver.SharesTableWith(crossSchemaOwned, owner));
        Assert.True(EntityMemberResolver.SharesTableWith(sameSchemaOwned, sameSchemaOwner));
    }

    [Fact]
    public void Owned_member_in_other_schema_resolves_as_navigation_not_flattened()
    {
        using var context = new SchemaContext();
        var owner = context.Model.FindEntityType(typeof(SchemaOwner))!;
        var sameSchemaOwner = context.Model.FindEntityType(typeof(SameSchemaOwner))!;

        var crossSchema = EntityMemberResolver.Resolve(owner, typeof(SchemaOwner).GetProperty(nameof(SchemaOwner.Owned))!);
        var sameSchema = EntityMemberResolver.Resolve(sameSchemaOwner, typeof(SameSchemaOwner).GetProperty(nameof(SameSchemaOwner.Owned))!);

        Assert.Equal(MemberResolutionKind.ReferenceNavigation, crossSchema.Kind);
        Assert.Equal(MemberResolutionKind.ComplexMember, sameSchema.Kind);
    }
}
