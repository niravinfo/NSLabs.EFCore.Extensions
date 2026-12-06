using NSLabs.EFCore.Extensions;

namespace NSLabs.EFCore.Extensions.Tests.Unit.Npgsql;

// JSON column writes are SQL Server-only for now (Task 3 phase 6 binds the target
// provider-neutrally, so the guard keeps the failure loud on PostgreSQL).
public class NpgsqlJsonWriteNotSupportedTests
{
    [Fact]
    public void Json_path_set_target_is_rejected_on_npgsql()
    {
        var ex = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact.City, "Austin"))));

        Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("only on SQL Server", ex.Message);
    }

    [Fact]
    public void Whole_container_set_target_is_rejected_on_npgsql()
    {
        var ex = Record.Exception(() => NpgsqlHarness.GenerateSingle(b => b
            .Update<Customer>(op => op
                .Where(x => x.Id == 1)
                .Set(x => x.Contact, new ContactInfo { Email = "a@b.c" }))));

        Assert.IsType<NotSupportedException>(ex);
        Assert.Contains("only on SQL Server", ex.Message);
    }
}
