# EF Core storage compatibility

Configure the database provider on the storage DbContext and register it with `UseEntityFrameworkCoreStorage<TDbContext>()`. Atomizer uses the registered DbContext and acquires advisory locks on its connection. Job polling shares a short lease across queues, so queue names that compare equal under the database collation cannot claim the same jobs.

- PostgreSQL uses Npgsql.
- SQL Server uses the Microsoft EF Core provider.
- MySQL supports `Microting.EntityFrameworkCore.MySql` with `UseMySql()` and Oracle's `MySql.EntityFrameworkCore` with `UseMySQL()`. Use Microting for MariaDB.

## Oracle MySQL timestamps

Oracle Connector/NET's default `DateTimeOffset` reader can lose fractional seconds. To preserve subsecond scheduling, map timestamps to UTC `DateTime` values and use `datetime(6)` columns. In a dedicated Atomizer storage context, configure the convention like this.

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

// In the DbContext
protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
{
    configurationBuilder.Properties<DateTimeOffset>()
        .HaveConversion<UtcDateTimeOffsetConverter>()
        .HavePrecision(6);
}

private sealed class UtcDateTimeOffsetConverter()
    : ValueConverter<DateTimeOffset, DateTime>(
        value => value.UtcDateTime,
        value => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc))
    );
```

For a shared context, apply the conversion to the Atomizer timestamp properties if the rest of the model uses a different mapping.

## Upgrading from provider-specific SQL

Stop old Atomizer instances before starting the new ones. Schedule upserts and partitioned inserts use a new coordination protocol.
