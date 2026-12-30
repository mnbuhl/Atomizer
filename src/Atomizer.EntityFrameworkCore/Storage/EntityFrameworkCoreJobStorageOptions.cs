namespace Atomizer.EntityFrameworkCore;

/// <summary>
/// Configures the Entity Framework Core storage backend for Atomizer.
/// </summary>
public class EntityFrameworkCoreJobStorageOptions
{
    /// <summary>
    /// Maximum time to wait for a storage write lease.
    /// </summary>
    /// <remarks>Default is 30 seconds. Polling attempts to acquire a lease without waiting.</remarks>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
