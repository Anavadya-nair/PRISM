using Microsoft.EntityFrameworkCore;
using Prism.Api.Data;
using Xunit;

namespace Prism.Tests.Api;

/// <summary>
/// The test suite runs on SQLite. These tests build the same model for PostgreSQL (no server needed) so that a
/// mapping that only breaks on Postgres is caught here rather than at first start of the Docker stack.
/// </summary>
public class PostgresSchemaTests
{
    private static string Script()
    {
        var options = new DbContextOptionsBuilder<PrismDbContext>()
            .UseNpgsql("Host=localhost;Database=prism;Username=prism;Password=unused")
            .Options;
        using var db = new PrismDbContext(options);
        return db.Database.GenerateCreateScript();
    }

    [Fact]
    public void Model_builds_for_postgres()
    {
        var sql = Script();
        Assert.Contains("CREATE TABLE", sql);
        Assert.Contains("\"Claims\"", sql);
        Assert.Contains("\"AuditLog\"", sql);
    }

    [Fact]
    public void Money_is_exact_numeric_on_postgres()
    {
        var sql = Script();
        Assert.Contains("\"ClaimedAmount\" numeric(18,2)", sql);
        Assert.Contains("\"PayableAmount\" numeric(18,2)", sql);
        Assert.DoesNotContain("\"ClaimedAmount\" bigint", sql);
    }

    [Fact]
    public void Timestamps_are_timezone_aware_on_postgres()
    {
        Assert.Contains("\"At\" timestamp with time zone", Script());
    }
}
