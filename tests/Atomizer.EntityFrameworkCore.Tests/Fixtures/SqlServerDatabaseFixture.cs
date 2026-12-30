using Atomizer.EntityFrameworkCore.Tests.TestSetup.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;

namespace Atomizer.EntityFrameworkCore.Tests.Fixtures;

[CollectionDefinition(nameof(SqlServerDatabaseFixture))]
public class SqlServerDatabaseFixture
    : BaseDatabaseFixture<SqlServerDbContext>,
        ICollectionFixture<SqlServerDatabaseFixture>
{
    public SqlServerDatabaseFixture()
        : base(
            new MsSqlBuilder()
                .WithImage(
                    Environment.GetEnvironmentVariable("ATOMIZER_SQL_SERVER_TEST_IMAGE")
                        ?? "mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04"
                )
                .Build()
        ) { }

    protected override SqlServerDbContext ConfigureDbContext()
    {
        var optionsBuilder = new DbContextOptionsBuilder<SqlServerDbContext>();
        var connectionString = new SqlConnectionStringBuilder(DatabaseContainer.GetConnectionString())
        {
            InitialCatalog = "atomizer",
        };
        optionsBuilder.UseSqlServer(connectionString.ConnectionString);

        return new SqlServerDbContext(optionsBuilder.Options, "Atomizer");
    }
}
