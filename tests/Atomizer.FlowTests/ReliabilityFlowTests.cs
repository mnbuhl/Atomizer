using Atomizer.FlowTests.Infrastructure;
using Atomizer.FlowTests.TestJobs;

namespace Atomizer.FlowTests;

public abstract partial class AtomizerFlowTests
{
    [Fact]
    public async Task HeartbeatRecovery_WhenStaleServerOwnsProcessingJob_ShouldReleaseAndProcessJob()
    {
        var host = await StartHostAsync(options => options.AutoStart = false);
        var key = NewKey();
        var staleInstanceId = $"stale-{key}";
        var jobId = await host.Client.EnqueueAsync(
            new FlowPayload(key),
            cancellation: TestContext.Current.CancellationToken
        );
        var job = await host.GetJobAsync(jobId, TestContext.Current.CancellationToken);
        job.Should().NotBeNull();
        job!.Lease(
            new LeaseToken(
                $"{staleInstanceId}{LeaseToken.Delimiter}{QueueKey.Default}{LeaseToken.Delimiter}{Guid.NewGuid():N}"
            ),
            DateTimeOffset.UtcNow.AddSeconds(-10),
            TimeSpan.FromMinutes(10)
        );
        await host.UpdateJobsAsync(new[] { job }, TestContext.Current.CancellationToken);
        await host.UpsertHeartbeatAsync(
            new AtomizerActiveServer
            {
                InstanceId = staleInstanceId,
                LastHeartbeatAt = DateTimeOffset.UtcNow.AddSeconds(-10),
            },
            TestContext.Current.CancellationToken
        );

        await host.StartAsync(TestContext.Current.CancellationToken);

        var completed = await host.WaitForJobAsync(
            jobId,
            job => job.Status == AtomizerJobStatus.Completed,
            TestContext.Current.CancellationToken
        );
        completed.LeaseToken.Should().BeNull();
        _recorder.AttemptsFor(key).Should().ContainSingle();
    }

    [Fact]
    public async Task VisibilityTimeout_WhenProcessingLeaseExpires_ShouldRetryAndCompleteJob()
    {
        var host = await StartHostAsync(options => options.AutoStart = false);
        var key = NewKey();
        var staleInstanceId = $"expired-{key}";
        var jobId = await host.Client.EnqueueAsync(
            new FlowPayload(key),
            cancellation: TestContext.Current.CancellationToken
        );
        var job = await host.GetJobAsync(jobId, TestContext.Current.CancellationToken);
        job.Should().NotBeNull();
        job!.Lease(
            new LeaseToken(
                $"{staleInstanceId}{LeaseToken.Delimiter}{QueueKey.Default}{LeaseToken.Delimiter}{Guid.NewGuid():N}"
            ),
            DateTimeOffset.UtcNow.AddSeconds(-10),
            TimeSpan.FromMilliseconds(100)
        );
        await host.UpdateJobsAsync(new[] { job }, TestContext.Current.CancellationToken);

        await host.StartAsync(TestContext.Current.CancellationToken);

        var completed = await host.WaitForJobAsync(
            jobId,
            job => job.Status == AtomizerJobStatus.Completed,
            TestContext.Current.CancellationToken
        );
        completed.LeaseToken.Should().BeNull();
        _recorder.AttemptsFor(key).Should().ContainSingle();
    }

    [Fact]
    public async Task VisibilityTimeout_WhenJobOutlastsTimeout_ShouldRunJobOnce()
    {
        // A second host competes for the same queue wherever the storage is shared between hosts.
        // The default 200 ms stale-server timeout lets either host recover the other's running job after a short stall,
        // which is a different path from the lease expiry tested here.
        Action<FlowHostOptions> configure = options =>
        {
            options.QueueVisibilityTimeout = TimeSpan.FromSeconds(1);
            options.ConfigureProcessing = processing => processing.StaleServerTimeout = TimeSpan.FromMinutes(1);
        };
        var host = await StartHostAsync(configure);
        await StartHostAsync(configure);
        var key = NewKey();

        var jobId = await host.Client.EnqueueAsync(
            new LongRunningFlowPayload(key, TimeSpan.FromSeconds(3.5)),
            cancellation: TestContext.Current.CancellationToken
        );

        var completed = await host.WaitForJobAsync(
            jobId,
            job => job.Status == AtomizerJobStatus.Completed,
            TestContext.Current.CancellationToken
        );
        var attempt = _recorder.AttemptsFor(key).Should().ContainSingle().Subject;
        completed.Attempts.Should().Be(1);
        completed.CompletedAt.Should().BeAfter(attempt.StartedAt.AddSeconds(3));
    }

    [Fact]
    public async Task VisibilityTimeout_WhenLeasedJobWaitsForWorkerPastTimeout_ShouldRunJobOnce()
    {
        var host = await StartHostAsync(options =>
        {
            options.AutoStart = false;
            options.QueueDegreeOfParallelism = 1;
            options.QueueVisibilityTimeout = TimeSpan.FromSeconds(1);
        });
        var key = NewKey();
        var payload = new LongRunningFlowPayload(key, TimeSpan.FromSeconds(2.5));
        for (var i = 0; i < 2; i++)
        {
            await host.Client.EnqueueAsync(payload, cancellation: TestContext.Current.CancellationToken);
        }

        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.WaitForJobsAsync(
            jobs => jobs.Count(job => job.Status == AtomizerJobStatus.Completed) == 2,
            "Both long-running jobs should complete.",
            TestContext.Current.CancellationToken
        );

        // Any duplicate would already be leased and queued behind the two originals.
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        _recorder.AttemptsFor(key).Select(attempt => attempt.JobId).Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task StopAsync_WhenInFlightJobExceedsGracePeriod_ShouldReleaseForNextHost()
    {
        var key = NewKey();
        var firstHost = await StartHostAsync(options =>
        {
            options.GracefulShutdownTimeout = TimeSpan.FromMilliseconds(100);
        });
        var jobId = await firstHost.Client.EnqueueAsync(
            new StopAndResumeFlowPayload(key),
            cancellation: TestContext.Current.CancellationToken
        );

        await _recorder.WaitForCountAsync(key, 1, TestContext.Current.CancellationToken);
        await firstHost.StopAsync(TestContext.Current.CancellationToken);
        var released = await firstHost.WaitForJobAsync(
            jobId,
            job => job.Status == AtomizerJobStatus.Pending,
            TestContext.Current.CancellationToken
        );
        released.LeaseToken.Should().BeNull();

        var secondHost = await StartHostAsync();
        var completed = await secondHost.WaitForJobAsync(
            jobId,
            job => job.Status == AtomizerJobStatus.Completed,
            TestContext.Current.CancellationToken
        );

        completed.Attempts.Should().Be(1);
        var attempts = _recorder.AttemptsFor(key);
        attempts.Count.Should().BeGreaterThanOrEqualTo(2);
        attempts.Select(attempt => attempt.JobId).Distinct().Should().ContainSingle().Which.Should().Be(jobId);
    }

    [Fact]
    public async Task JobRetention_WhenTerminalJobExpires_ShouldDeleteJob()
    {
        var host = await StartHostAsync(options => options.JobRetention = TimeSpan.FromMilliseconds(200));
        var key = NewKey();

        var jobId = await host.Client.EnqueueAsync(
            new FlowPayload(key),
            cancellation: TestContext.Current.CancellationToken
        );
        await host.WaitForJobAsync(
            jobId,
            job => job.Status == AtomizerJobStatus.Completed,
            TestContext.Current.CancellationToken
        );

        await WaitUntilDeletedAsync(host, jobId);
    }
}
