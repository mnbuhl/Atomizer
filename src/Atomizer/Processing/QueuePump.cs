using System.Threading.Channels;
using Atomizer.Abstractions;
using Atomizer.Core;
using Microsoft.Extensions.Logging;

namespace Atomizer.Processing;

internal interface IQueuePump
{
    void Start(CancellationToken cancellationToken);
    Task StopAsync(TimeSpan gracePeriod, CancellationToken cancellationToken);
}

internal sealed class QueuePump : IQueuePump
{
    private readonly QueueOptions _queue;
    private readonly ILogger<QueuePump> _logger;
    private readonly IAtomizerServiceScopeFactory _serviceScopeFactory;
    private readonly IJobWorkerFactory _workerFactory;
    private readonly IQueuePoller _poller;
    private readonly IAtomizerClock _clock;

    private readonly Channel<JobBatch> _channel;
    private readonly List<Task> _workers = new List<Task>();
    private readonly InFlightJobs _inFlightJobs = new InFlightJobs();
    private readonly LeaseRenewer _leaseRenewer;
    private Task _leaseRenewal = Task.CompletedTask;

    private CancellationTokenSource _ioCts = new CancellationTokenSource();
    private CancellationTokenSource _executionCts = new CancellationTokenSource();
    private readonly CancellationTokenSource _leaseRenewalCts = new CancellationTokenSource();

    private readonly LeaseToken _leaseToken;

    public QueuePump(
        QueueOptions queue,
        IQueuePoller poller,
        IAtomizerServiceScopeFactory serviceScopeFactory,
        ILogger<QueuePump> logger,
        IJobWorkerFactory workerFactory,
        AtomizerRuntimeIdentity identity,
        IAtomizerClock clock
    )
    {
        _queue = queue;
        _poller = poller;
        _serviceScopeFactory = serviceScopeFactory;
        _logger = logger;
        _workerFactory = workerFactory;
        _clock = clock;

        _channel = Channel.CreateBounded<JobBatch>(
            new BoundedChannelOptions(Math.Max(1, _queue.DegreeOfParallelism) * Math.Max(1, _queue.BatchSize))
            {
                SingleReader = false,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
            }
        );

        _leaseToken = new LeaseToken($"{identity.InstanceId}:*:{_queue.QueueKey}:*:{Guid.NewGuid():N}");
        _leaseRenewer = new LeaseRenewer(_queue, _leaseToken, _inFlightJobs, serviceScopeFactory, clock, logger);
    }

    public void Start(CancellationToken cancellationToken)
    {
        _ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _executionCts = new CancellationTokenSource();

        _logger.LogInformation(
            "Starting queue '{QueueKey}' with {Workers} workers",
            _queue.QueueKey,
            _queue.DegreeOfParallelism
        );

        // Start lease renewal. It outlives the I/O token so that jobs draining during shutdown keep their leases.
        _leaseRenewal = Task.Run(() => _leaseRenewer.RunAsync(_leaseRenewalCts.Token), CancellationToken.None);

        // Start poller
        _ = Task.Run(
            async () => await _poller.RunAsync(_queue, _leaseToken, _inFlightJobs, _channel, _ioCts.Token),
            _ioCts.Token
        );

        // Start workers
        var workers = Math.Max(1, _queue.DegreeOfParallelism);
        for (int i = 0; i < workers; i++)
        {
            var worker = _workerFactory.Create(_queue.QueueKey, i);

            var task = Task.Run(
                async () => await worker.RunAsync(_channel.Reader, _inFlightJobs, _ioCts.Token, _executionCts.Token),
                CancellationToken.None
            );

            _workers.Add(task);
        }
    }

    public async Task StopAsync(TimeSpan gracePeriod, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping queue '{QueueKey}'...", _queue.QueueKey);

        // 1) Enter draining mode: stop leasing & fetching new jobs immediately
        _ioCts.Cancel(); // Signal poller to stop fetching new jobs & job worker to stop reading from the channel
        _channel.Writer.TryComplete();

        // 2) Wait for all workers to finish processing current jobs until grace period expires
        var workers = _workers.ToArray();
        Task allWorkers = Task.WhenAll(workers);
        Task deadline = Task.Delay(gracePeriod, cancellationToken);

        var finished = await Task.WhenAny(allWorkers, deadline);

        if (finished == deadline)
        {
            _logger.LogWarning(
                "Graceful shutdown timeout for queue '{QueueKey}' reached, forcing stop",
                _queue.QueueKey
            );

            // 3) Cancel execution for long-running jobs
            try
            {
                _executionCts.Cancel();
            }
            catch
            {
                _logger.LogDebug("Error cancelling execution for queue '{QueueKey}'", _queue.QueueKey);
            }
        }

        // 4) Stop renewing leases before they are released
        _leaseRenewalCts.Cancel();
        await _leaseRenewal;

        // 5) Release any remaining leases for this pump
        try
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var releaseCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
            releaseCts.CancelAfter(TimeSpan.FromSeconds(5));
            var released = await scope.Storage.ReleaseLeasedAsync(_leaseToken, _clock.UtcNow, releaseCts.Token);
            if (released > 0)
                _logger.LogInformation(
                    "Released {Count} leased job(s) for queue '{QueueKey}'",
                    released,
                    _queue.QueueKey
                );
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error releasing leased jobs for queue '{QueueKey}'. Jobs will reappear after visibility timeout",
                _queue.QueueKey
            );
        }
        finally
        {
            _ioCts.Dispose();
            _executionCts.Dispose();
            _leaseRenewalCts.Dispose();
        }

        _logger.LogInformation("Queue '{QueueKey}' stopped", _queue.QueueKey);
    }
}
