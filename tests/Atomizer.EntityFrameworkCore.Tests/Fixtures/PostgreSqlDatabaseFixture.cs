using Atomizer.EntityFrameworkCore.Tests.TestSetup.Postgres;
using DotNet.Testcontainers.Builders;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace Atomizer.EntityFrameworkCore.Tests.Fixtures;

[CollectionDefinition(nameof(PostgreSqlDatabaseFixture))]
public class PostgreSqlDatabaseFixture
    : BaseDatabaseFixture<PostgresDbContext>,
        ICollectionFixture<PostgreSqlDatabaseFixture>
{
    public PostgreSqlDatabaseFixture()
        : base(
            new PostgreSqlBuilder()
                .WithDatabase("atomizer")
                .WithUsername("postgres")
                .WithPassword("secret")
                .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(5432))
                .Build()
        ) { }

    protected override void ConfigureProvider(DbContextOptionsBuilder options)
    {
        options.UseNpgsql(DatabaseContainer.GetConnectionString());
    }

    protected override PostgresDbContext CreateDbContext(DbContextOptions<PostgresDbContext> options) =>
        new(options, "Atomizer");
}
