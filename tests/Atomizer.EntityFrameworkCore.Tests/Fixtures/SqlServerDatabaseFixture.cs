using Atomizer.EntityFrameworkCore.Tests.TestSetup.SqlServer;
using EntityFrameworkCore.Locking;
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

    protected override SqlServerDbContext ConfigureDbContext()
    {
        var optionsBuilder = new DbContextOptionsBuilder<SqlServerDbContext>();
        var connectionString = new SqlConnectionStringBuilder(DatabaseContainer.GetConnectionString())
        {
            InitialCatalog = "atomizer",
        };
        optionsBuilder.UseSqlServer(connectionString.ConnectionString);

        return new SqlServerDbContext(optionsBuilder.UseLocking().Options, "Atomizer");
    }
}
