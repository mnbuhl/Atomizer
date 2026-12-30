using EntityFrameworkCore.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Atomizer.EntityFrameworkCore.Storage;

internal static class LockingDbContextOptions
{
    public static DbContextOptions Create(DbContext context)
    {
        var builder = new DbContextOptionsBuilder();
        var infrastructure = (IDbContextOptionsBuilderInfrastructure)builder;
        var options = context.GetService<IDbContextOptions>();

        foreach (var extension in options.Extensions)
        {
            infrastructure.AddOrUpdateExtension(
                extension is RelationalOptionsExtension relational
                    ? relational.WithConnection(null, owned: false)
                    : extension
            );
        }

        // Only locked reads and advisory locks use this context. Writes stay on the application context.
        return builder.UseLocking().UseModel(context.Model).Options;
    }
}
