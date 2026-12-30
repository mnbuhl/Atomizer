using Atomizer.EntityFrameworkCore.Tests.TestSetup;
using Atomizer.EntityFrameworkCore.Tests.TestSetup.MySql;
using DotNet.Testcontainers.Builders;
using EntityFrameworkCore.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Testcontainers.MySql;

namespace Atomizer.EntityFrameworkCore.Tests.Fixtures;

[CollectionDefinition(nameof(MySqlDatabaseFixture))]
public class MySqlDatabaseFixture : BaseDatabaseFixture<MySqlDbContext>, ICollectionFixture<MySqlDatabaseFixture>
{
    public MySqlDatabaseFixture()
        : base(
            new MySqlBuilder()
                .WithDatabase("atomizer")
                .WithUsername("root")
                .WithPassword("secret")
                .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(3306))
                .Build()
        ) { }

    public TestDbContext CreateOracleDbContext() =>
        new OracleMySqlDbContext(
            new DbContextOptionsBuilder<OracleMySqlDbContext>()
                .UseMySQL(DatabaseContainer.GetConnectionString())
                .UseLocking()
                .Options
        );

    protected override void ConfigureProvider(DbContextOptionsBuilder options)
    {
        options.UseMySql(
            DatabaseContainer.GetConnectionString(),
            ServerVersion.AutoDetect(DatabaseContainer.GetConnectionString())
        );
    }

    protected override MySqlDbContext CreateDbContext(DbContextOptions<MySqlDbContext> options) => new(options);

    private sealed class UtcDateTimeOffsetConverter()
        : ValueConverter<DateTimeOffset, DateTime>(
            value => value.UtcDateTime,
            value => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc))
        );

    private sealed class OracleMySqlDbContext(DbContextOptions<OracleMySqlDbContext> options) : TestDbContext(options)
    {
        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            configurationBuilder
                .Properties<DateTimeOffset>()
                .HaveConversion<UtcDateTimeOffsetConverter>()
                .HavePrecision(6);
        }
    }
}
