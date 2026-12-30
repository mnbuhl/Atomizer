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
        : base(new MsSqlBuilder().WithImage("mcr.microsoft.com/mssql/azure-sql-db-server:latest").Build()) { }

    protected override void ConfigureProvider(DbContextOptionsBuilder options)
    {
        var connectionString = new SqlConnectionStringBuilder(DatabaseContainer.GetConnectionString())
        {
            InitialCatalog = "atomizer",
        };
        options.UseSqlServer(connectionString.ConnectionString);
    }

    protected override SqlServerDbContext CreateDbContext(DbContextOptions<SqlServerDbContext> options) =>
        new(options, "Atomizer");
}
