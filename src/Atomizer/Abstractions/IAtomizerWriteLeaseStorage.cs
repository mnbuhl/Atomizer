namespace Atomizer.Abstractions;

/// <summary>
/// Storage that relies on the Atomizer caller to hold a lease around compound writes.
/// </summary>
public interface IAtomizerWriteLeaseStorage
{
    /// <summary>
    /// Acquires the lease, runs the write, and returns its result after the lease commits.
    /// Acquisition failures are surfaced to the caller.
    /// </summary>
    Task<TResult> ExecuteInWriteLeaseAsync<TResult>(
        QueueKey queue,
        Func<CancellationToken, Task<TResult>> write,
        CancellationToken cancellationToken
    );
}
