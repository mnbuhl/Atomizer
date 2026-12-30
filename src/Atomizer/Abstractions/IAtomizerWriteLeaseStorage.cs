namespace Atomizer.Abstractions;

/// <summary>
/// Storage that relies on the Atomizer caller to hold a lease around compound writes.
/// </summary>
public interface IAtomizerWriteLeaseStorage
{
    /// <summary>
    /// Reads a schedule for mutation, holding its row lock until the caller's write lease ends.
    /// </summary>
    Task<AtomizerSchedule?> GetScheduleForUpdateAsync(Guid scheduleId, CancellationToken cancellationToken);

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
