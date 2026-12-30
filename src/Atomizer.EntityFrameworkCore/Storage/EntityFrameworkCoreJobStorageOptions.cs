namespace Atomizer.EntityFrameworkCore;

/// <summary>
/// Configures the Entity Framework Core storage backend for Atomizer.
/// </summary>
public class EntityFrameworkCoreJobStorageOptions
{
    /// <summary>
    /// Maximum time to wait to start a polling transaction or acquire a storage write lock.
    /// </summary>
    /// <remarks>Default is 30 seconds. A polling timeout skips the current tick. A write lock timeout fails the write.</remarks>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
