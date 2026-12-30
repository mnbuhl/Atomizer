using Atomizer.EntityFrameworkCore.Tests.TestSetup;
using DotNet.Testcontainers.Containers;
using EntityFrameworkCore.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atomizer.EntityFrameworkCore.Tests.Fixtures;

public abstract class BaseDatabaseFixture<TDbContext> : IAsyncLifetime
    where TDbContext : TestDbContext
{
    protected readonly IDatabaseContainer DatabaseContainer;

    public TDbContext DbContext { get; protected set; } = null!;

    protected BaseDatabaseFixture(IDatabaseContainer databaseContainer)
    {
        DatabaseContainer = databaseContainer;
    }

    public async ValueTask InitializeAsync()
    {
        await DatabaseContainer.StartAsync();
        DbContext = CreateNewDbContext();

        await DbContext.Database.EnsureCreatedAsync();
    }

    protected abstract void ConfigureProvider(DbContextOptionsBuilder options);
    protected abstract TDbContext CreateDbContext(DbContextOptions<TDbContext> options);

    public void AddDbContext(IServiceCollection services)
    {
        services.AddDbContext<TDbContext>(ConfigureProvider);
        services.AddScoped(sp => CreateDbContext(sp.GetRequiredService<DbContextOptions<TDbContext>>()));
    }

    public TDbContext CreateNewDbContext()
    {
        var options = new DbContextOptionsBuilder<TDbContext>();
        ConfigureProvider(options);
        return CreateDbContext(options.UseLocking().Options);
    }

    public async ValueTask DisposeAsync()
    {
        await DbContext.DisposeAsync();
        await DatabaseContainer.StopAsync();
        await DatabaseContainer.DisposeAsync();
    }
}
