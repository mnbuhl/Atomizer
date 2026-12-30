namespace Atomizer;

/// <summary>
/// Configuration options for a single Atomizer processing queue.
/// </summary>
public sealed class QueueOptions
{
    /// <summary>
    /// Gets the key identifying this queue.
    /// </summary>
    public QueueKey QueueKey { get; private set; }

    /// <summary>
    /// Gets or sets the batch size for processing jobs.
    /// <remarks>Default is 10, meaning that the queue will batch 10 jobs at a time.</remarks>
    /// </summary>
    public int BatchSize { get; set; } = 10;

    /// <summary>
    /// Gets or sets the degree of parallelism for processing jobs.
    /// <remarks>Default is 4, meaning that the queue will process up to 4 jobs in parallel.</remarks>
    /// </summary>
    public int DegreeOfParallelism { get; set; } = 4;

    /// <summary>
    /// Gets or sets how long a leased job stays invisible to other workers without its lease being renewed.
    /// <remarks>
    /// Default is 10 minutes. The lease is renewed while the job waits for a worker or runs, so a job may take longer
    /// than this. The timeout decides how soon a job can be picked up again when its worker stops renewing the lease.
    /// </remarks>
    /// </summary>
    public TimeSpan VisibilityTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Gets or sets the interval at which the atomizer checks for storage updates.
    /// <remarks>Default is 15 seconds, meaning that the atomizer will check for storage updates every 15 seconds.</remarks>
    /// </summary>
    public TimeSpan StorageCheckInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Gets the interval at which the internal processing loop ticks.
    /// <remarks>
    /// Default is 1 second. The setter is internal so that test assemblies (via InternalsVisibleTo)
    /// can reduce the tick interval for timing-sensitive flow tests without exposing mutation to external consumers.
    /// </remarks>
    /// </summary>
    public TimeSpan TickInterval { get; internal set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Initializes a new <see cref="QueueOptions"/> with the specified queue key.
    /// </summary>
    /// <param name="queueKey">The queue key identifying this queue.</param>
    public QueueOptions(QueueKey queueKey)
    {
        QueueKey = queueKey;
    }
}
