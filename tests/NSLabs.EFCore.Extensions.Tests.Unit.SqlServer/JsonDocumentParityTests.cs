using System.Linq.Expressions;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using NSLabs.EFCore.Extensions.Internal;

namespace NSLabs.EFCore.Extensions.Tests.Unit.SqlServer;

// EF-parity whole-document JSON writes: SerializeJsonDocument must produce the same
// document EF Core itself writes for a ToJson() container (EF JsonValueReaderWriters,
// GetJsonPropertyName names, EF layout), not plain System.Text.Json serialization.
public enum ParityStatus
{
    Draft,
    Shipped
}

public sealed class ParityAddress
{
    public string? Street { get; set; }

    public string? Zip { get; set; }
}

public sealed class ParityLine
{
    public int Qty { get; set; }
}

public sealed class ParityContact
{
    public string? City { get; set; }

    public string? Email { get; set; }

    [JsonPropertyName("zip_code")]
    public int ZipCode { get; set; }

    public ParityStatus Status { get; set; }

    public ParityAddress? Address { get; set; }

    public List<string>? Tags { get; set; }

    public List<ParityLine>? Lines { get; set; }
}

public sealed class ParityCustomer
{
    public int Id { get; set; }

    public ParityContact? Contact { get; set; }
}

public sealed class FieldContact
{
    private string? _note = "N";

    public string? Name { get; set; }

    public string? PeekNote() => _note;
}

public sealed class FieldOwner
{
    public int Id { get; set; }

    public FieldContact? Contact { get; set; }
}

// Property with a transforming getter over a backing field. Under EF's default
// PreferField access mode EF reads the field; the CLR getter must not be invoked.
public sealed class TransformingGetterContact
{
    private readonly string? _city = "abc";

    public string? City => _city?.ToUpperInvariant();
}

public sealed class TransformingGetterOwner
{
    public int Id { get; set; }

    public TransformingGetterContact? Contact { get; set; }
}

public sealed class ParityNode
{
    public string? Name { get; set; }

    public ParityNode? Child { get; set; }
}

public sealed class NodeOwner
{
    public int Id { get; set; }

    public ParityNode? Node { get; set; }
}

public sealed class RouteStop
{
    public int Qty { get; set; }
}

public sealed class RouteDetails
{
    public string? Name { get; set; }

    public List<RouteStop>? Stops { get; set; }
}

public sealed class RouteOwner
{
    public int Id { get; set; }

    public RouteDetails? Details { get; set; }
}

public sealed class RouteCollectionOwner
{
    public int Id { get; set; }

    public List<RouteStop>? Stops { get; set; }
}

public sealed class ByteJsonContact
{
    public byte[]? Data { get; set; }

    public string? City { get; set; }
}

public sealed class ByteJsonCustomer
{
    public int Id { get; set; }

    public ByteJsonContact? Contact { get; set; }
}

public sealed class JsonDocumentParityTests
{
    private sealed class ParityContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder.UseSqlServer("Server=none;");

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ParityCustomer>(e => e.OwnsOne(x => x.Contact, b =>
            {
                b.ToJson();
                b.Property(x => x.Status).HasConversion<string>();
                b.Property(x => x.Email).HasJsonPropertyName("email_addr");
                b.OwnsOne(x => x.Address);
                b.OwnsMany(x => x.Lines);
            }));

            modelBuilder.Entity<FieldOwner>(e => e.OwnsOne(x => x.Contact, b =>
            {
                b.ToJson();
                b.Property<string>("_note");
            }));

            modelBuilder.Entity<TransformingGetterOwner>(e => e.OwnsOne(x => x.Contact, b =>
            {
                b.ToJson();
                b.Property(x => x.City);
            }));

            modelBuilder.Entity<NodeOwner>(e => e.ComplexProperty(x => x.Node, b => b.ToJson()));

            modelBuilder.Entity<RouteOwner>(e => e.ComplexProperty(x => x.Details, b =>
            {
                b.ToJson();
                b.ComplexCollection(y => y.Stops);
            }));

            modelBuilder.Entity<RouteCollectionOwner>(e => e.ComplexCollection(x => x.Stops, b => b.ToJson()));

            modelBuilder.Entity<ByteJsonCustomer>(e => e.OwnsOne(x => x.Contact, b => b.ToJson()));

        }
    }

    private static string? Serialize<TOwner>(string memberName, object? value)
        where TOwner : class
    {
        using var context = new ParityContext();
        var entityType = context.Model.FindEntityType(typeof(TOwner))!;
        var navigation = entityType.FindNavigation(memberName);
        var complexProperty = entityType.FindComplexProperty(memberName);
        ITypeBase containerType = (ITypeBase?)navigation?.TargetEntityType
            ?? complexProperty?.ComplexType
            ?? throw new InvalidOperationException($"'{memberName}' is neither a navigation nor a complex property on '{typeof(TOwner).Name}'.");
        var isCollection = navigation?.IsCollection ?? complexProperty!.IsCollection;
        return (string?)ModelBinder.SerializeJsonDocument(containerType, value, isCollection);
    }

    private static ParityContact SampleContact() => new()
    {
        City = null,
        Email = "a@b.c",
        Status = ParityStatus.Shipped,
        Tags = ["x"],
        Lines = [new ParityLine { Qty = 2 }]
    };

    [Fact]
    public void serialized_document_matches_ef_shape()
    {
        var document = Serialize<ParityCustomer>("Contact", SampleContact());

        Assert.Equal(
            "{\"City\":null,\"email_addr\":\"a@b.c\",\"Status\":\"Shipped\",\"Tags\":[\"x\"],\"zip_code\":0,\"Address\":null,\"Lines\":[{\"Qty\":2}]}",
            document);
    }

    [Fact]
    public void null_value_is_sql_null()
    {
        Assert.Null(Serialize<ParityCustomer>("Contact", null));
    }

    [Fact]
    public void field_backed_member_is_written()
    {
        var document = Serialize<FieldOwner>("Contact", new FieldContact());

        // Exact shape: EF name sort (Name before _note); the header comment pins the
        // field-backed headline behavior, so assert the whole document.
        Assert.Equal("{\"Name\":null,\"_note\":\"N\"}", document);
    }

    [Fact]
    public void prefer_field_transforming_getter_writes_backing_field_like_ef()
    {
        // EF's default PreferField mode reads the backing field ("abc") on
        // SaveChanges; invoking the transforming getter would write "ABC".
        var document = Serialize<TransformingGetterOwner>("Contact", new TransformingGetterContact());

        Assert.Equal("{\"City\":\"abc\"}", document);
    }

    [Fact]
    public void shadow_property_is_skipped()
    {
        var document = Serialize<ParityCustomer>("Contact", SampleContact());

        Assert.DoesNotContain("ParityCustomerId", document);
        Assert.DoesNotContain("CustomerId", document);
    }

    [Fact]
    public void fluent_json_rename_honored()
    {
        var document = Serialize<ParityCustomer>("Contact", SampleContact());

        Assert.Contains("\"email_addr\":\"a@b.c\"", document);
        Assert.Contains("\"zip_code\":0", document);
    }

    [Fact]
    public void owned_collection_writes_array_of_objects()
    {
        var document = Serialize<ParityCustomer>("Contact", SampleContact());

        Assert.Contains("\"Lines\":[{\"Qty\":2}]", document);
    }

    [Fact]
    public void null_nested_object_writes_json_null()
    {
        var document = Serialize<ParityCustomer>("Contact", SampleContact());

        Assert.Contains("\"Address\":null", document);
    }

    [Fact]
    public void empty_collections_write_empty_arrays()
    {
        var contact = SampleContact();
        contact.Tags = [];
        contact.Lines = [];

        var document = Serialize<ParityCustomer>("Contact", contact);

        // Exact shape: an empty collection stays an explicit JSON array, never null (a
        // headline spec goal), so assert the whole document.
        Assert.Equal("{\"City\":null,\"email_addr\":\"a@b.c\",\"Status\":\"Shipped\",\"Tags\":[],\"zip_code\":0,\"Address\":null,\"Lines\":[]}", document);
    }

    [Fact]
    public void recursive_complex_writes_nested_child()
    {
        var document = Serialize<NodeOwner>("Node", new ParityNode
        {
            Name = "a",
            Child = new ParityNode { Name = "b" }
        });

        // EF's metadata for the nested Child complex type carries only Name (EF does not
        // expand the self-reference further), and EF's own saved document for this shape
        // is exactly this string (spike-verified on EF 11 Sqlite SaveChanges).
        Assert.Equal("{\"Name\":\"a\",\"Child\":{\"Name\":\"b\"}}", document);
    }

    // A primitive-collection member (List<string> Tags) inside a ToJson() container is a
    // JSON array, not a scalar: per-path patches emit the terminal value as a scalar
    // parameter (JSON_MODIFY / json_set / to_jsonb), and ConvertToProvider turns the
    // collection into a JSON string via CollectionToJsonStringConverter, which the
    // patch functions would store as a JSON string instead of an array. Reject at
    // bind time and direct users to a whole-document Set (which serializes the
    // array correctly through EF's JsonValueReaderWriters).
    [Fact]
    public void per_path_set_on_primitive_collection_throws()
    {
        using var context = new ParityContext();
        var entityType = context.Model.FindEntityType(typeof(ParityCustomer))!;

        var ex = Assert.Throws<NotSupportedException>(() => ModelBinder.ResolveSetTarget(
            (Expression<Func<ParityCustomer, object?>>)(x => x.Contact!.Tags), entityType));

        Assert.Contains("primitive collection", ex.Message);
        Assert.Contains("$.Tags", ex.Message);
        Assert.Contains("whole JSON container", ex.Message);
    }

    [Fact]
    public void per_path_set_on_scalar_member_still_resolves()
    {
        using var context = new ParityContext();
        var entityType = context.Model.FindEntityType(typeof(ParityCustomer))!;

        var target = ModelBinder.ResolveSetTarget(
            (Expression<Func<ParityCustomer, object?>>)(x => x.Contact!.City), entityType);

        Assert.Equal("City", target.Property!.Name);
        Assert.Equal("Contact", target.ContainerColumnName);
        Assert.Equal("$.City", target.JsonPatchPath);
    }

    [Fact]
    public void wrong_runtime_type_throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => Serialize<ParityCustomer>("Contact", "not-a-contact"));

        Assert.Contains(nameof(ParityContact), ex.Message);
    }
    [Fact]
    public void nested_complex_collection_writes_array_of_objects()
    {
        var document = Serialize<RouteOwner>("Details", new RouteDetails
        {
            Name = "r",
            Stops = [new RouteStop { Qty = 1 }, new RouteStop { Qty = 2 }]
        });

        Assert.Equal("{\"Name\":\"r\",\"Stops\":[{\"Qty\":1},{\"Qty\":2}]}", document);
    }

    [Fact]
    public void root_complex_collection_writes_array_document()
    {
        var document = Serialize<RouteCollectionOwner>("Stops", new List<RouteStop>
        {
            new() { Qty = 1 },
            new() { Qty = 2 }
        });

        Assert.Equal("[{\"Qty\":1},{\"Qty\":2}]", document);
    }

    // Review item 11: EF stores a byte[] JSON member as base64 text. Whole-document
    // writes use EF's writer and keep working; that base64 shape is pinned here so
    // the read-side guard below cannot be mistaken for a write-side break.
    [Fact]
    public void byte_array_member_writes_base64_in_whole_document()
    {
        var document = Serialize<ByteJsonCustomer>("Contact", new ByteJsonContact { Data = new byte[] { 1, 2, 3 }, City = "A" });

        Assert.Contains("\"Data\":\"AQID\"", document);
    }

    // Review item 11: provider JSON reads CAST the base64 text to binary without
    // decoding it (SQL Server varbinary, PostgreSQL bytea, SQLite bare text), so a
    // byte[] comparison can never match. Reads must fail loud instead.
    [Fact]
    public void json_byte_array_predicate_read_throws()
    {
        using var context = new ParityContext();
        var entityType = context.Model.FindEntityType(typeof(ByteJsonCustomer))!;
        Expression<Func<ByteJsonCustomer, bool>> predicate = x => x.Contact!.Data == new byte[] { 1, 2, 3 };

        var ex = Assert.Throws<NotSupportedException>(() => LinqPredicateTranslator.Translate(predicate, entityType, predicate.Parameters[0]));

        Assert.Contains("byte[]", ex.Message);
    }

    [Fact]
    public void per_path_set_on_byte_array_throws()
    {
        using var context = new ParityContext();
        var entityType = context.Model.FindEntityType(typeof(ByteJsonCustomer))!;

        var ex = Assert.Throws<NotSupportedException>(() => ModelBinder.ResolveSetTarget(
            (Expression<Func<ByteJsonCustomer, object?>>)(x => x.Contact!.Data), entityType));

        Assert.Contains("byte[]", ex.Message);
    }

    // Review item 10 (nested shape): a whole nested JSON sub-document used as a
    // scalar is already named by ResolveChain's sub-document diagnostic (unlike the
    // direct whole-container shape, which reached "not part of the EF model").
    // Pin that diagnostic so the predicate fix cannot regress it.
    [Fact]
    public void nested_whole_json_container_null_check_names_the_sub_document()
    {
        using var context = new ParityContext();
        var entityType = context.Model.FindEntityType(typeof(ParityCustomer))!;
        Expression<Func<ParityCustomer, bool>> predicate = x => x.Contact!.Address == null;

        var ex = Assert.Throws<InvalidOperationException>(() => LinqPredicateTranslator.Translate(predicate, entityType, predicate.Parameters[0]));

        Assert.Contains("Contact.Address", ex.Message);
        Assert.Contains("not supported", ex.Message);
    }


}