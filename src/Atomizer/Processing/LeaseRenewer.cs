using Atomizer.Abstractions;
using Atomizer.Core;
using Microsoft.Extensions.Logging;

namespace Atomizer.Processing;

/// <summary>
/// Keeps the leases of in-flight jobs alive, so that a job outlasting its visibility timeout is not picked up again.
/// </summary>
internal sealed class LeaseRenewer
{
    // Renewing three times per visibility timeout lets a lease survive a failed renewal.
    private const int RenewalsPerVisibilityTimeout = 3;

    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan MaxInterval = TimeSpan.FromHours(1);

    private readonly QueueOptions _queue;
    private readonly LeaseToken _leaseToken;
    private readonly InFlightJobs _inFlightJobs;
    private readonly IAtomizerServiceScopeFactory _serviceScopeFactory;
    private readonly IAtomizerClock _clock;
    private readonly ILogger _logger;

    public LeaseRenewer(
        QueueOptions queue,
        LeaseToken leaseToken,
        InFlightJobs inFlightJobs,
        IAtomizerServiceScopeFactory serviceScopeFactory,
        IAtomizerClock clock,
        ILogger logger
    )
    {
        _queue = queue;
        _leaseToken = leaseToken;
        _inFlightJobs = inFlightJobs;
        _serviceScopeFactory = serviceScopeFactory;
        _clock = clock;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var interval = GetInterval(_queue.VisibilityTimeout);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, ct);
                await RenewAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error renewing job leases for queue '{QueueKey}'", _queue.QueueKey);
            }
        }
    }

    private async Task RenewAsync(CancellationToken ct)
    {
        var jobIds = _inFlightJobs.Snapshot();
        if (jobIds.Count == 0)
            return;

        using var scope = _serviceScopeFactory.CreateScope();
        var renewed = await scope.Storage.RenewLeasesAsync(
            _leaseToken,
            jobIds,
            _clock.UtcNow,
            _queue.VisibilityTimeout,
            ct
        );

        _logger.LogDebug(
            "Renewed {Renewed} of {Count} job lease(s) for queue '{QueueKey}'",
            renewed,
            jobIds.Count,
            _queue.QueueKey
        );
    }

    private static TimeSpan GetInterval(TimeSpan visibilityTimeout)
    {
        var interval = TimeSpan.FromTicks(visibilityTimeout.Ticks / RenewalsPerVisibilityTimeout);
        if (interval < MinInterval)
            return MinInterval;

        return interval > MaxInterval ? MaxInterval : interval;
    }
}
