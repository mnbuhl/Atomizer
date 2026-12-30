using Atomizer.Abstractions;
using Atomizer.Core;
using Atomizer.Processing;

namespace Atomizer.Tests.Processing;

/// <summary>
/// Unit tests for <see cref="LeaseRenewer"/>.
/// </summary>
public class LeaseRenewerTests
{
    private static readonly TimeSpan VisibilityTimeout = TimeSpan.FromMilliseconds(60);

    private readonly IAtomizerStorage _storage = Substitute.For<IAtomizerStorage>();
    private readonly TestableLogger _logger = Substitute.For<TestableLogger>();
    private readonly InFlightJobs _inFlightJobs = new InFlightJobs();
    private readonly LeaseToken _leaseToken = new LeaseToken("instance:*:default:*:lease");
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly LeaseRenewer _sut;

    public LeaseRenewerTests()
    {
        var clock = Substitute.For<IAtomizerClock>();
        clock.UtcNow.Returns(_now);
        var scope = Substitute.For<IAtomizerServiceScope>();
        scope.Storage.Returns(_storage);
        var scopeFactory = Substitute.For<IAtomizerServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        var queue = new QueueOptions(QueueKey.Default) { VisibilityTimeout = VisibilityTimeout };
        _sut = new LeaseRenewer(queue, _leaseToken, _inFlightJobs, scopeFactory, clock, _logger);
    }

    [Fact]
    public async Task RunAsync_WhenRenewalFails_ShouldLogErrorAndRenewAgain()
    {
        // Arrange
        var job = AtomizerJob.Create(QueueKey.Default, typeof(string), "payload", _now, _now);
        _inFlightJobs.Add(new[] { job });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        var calls = 0;
        _storage
            .RenewLeasesAsync(
                _leaseToken,
                Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == job.Id),
                _now,
                VisibilityTimeout,
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                if (++calls == 1)
                    throw new InvalidOperationException("storage unavailable");

                cts.Cancel();
                return 1;
            });

        // Act
        await _sut.RunAsync(cts.Token);

        // Assert
        calls.Should().Be(2);
        _logger.Received(1).LogError(Arg.Any<Exception>(), $"Error renewing job leases for queue '{QueueKey.Default}'");
    }

    [Fact]
    public async Task RunAsync_WhenNoJobsAreInFlight_ShouldNotCallStorage()
    {
        // Arrange
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        // Act
        await _sut.RunAsync(cts.Token);

        // Assert
        _storage.ReceivedCalls().Should().BeEmpty();
    }
}
