using Atomizer.Core;
using Atomizer.EntityFrameworkCore.Entities;
using Atomizer.EntityFrameworkCore.Storage;
using Atomizer.EntityFrameworkCore.Tests.Fixtures;
using Atomizer.EntityFrameworkCore.Tests.TestSetup;
using Atomizer.Tests.Utilities;
using Atomizer.Tests.Utilities.Stubs;
using Atomizer.Tests.Utilities.TestJobs;
using AwesomeAssertions;
using EntityFrameworkCore.Locking;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Atomizer.EntityFrameworkCore.Tests.Storage;

public abstract class EntityFrameworkCoreStorageTests : IAsyncLifetime
{
    private readonly Func<TestDbContext> _dbContextFactory;
    private readonly Func<TestDbContext, EntityFrameworkCoreStorage<TestDbContext>> _storageFactory;
    private readonly IAtomizerClock _clock = Substitute.For<IAtomizerClock>();

    private readonly TestableLogger<EntityFrameworkCoreStorage<TestDbContext>> _logger = Substitute.For<
        TestableLogger<EntityFrameworkCoreStorage<TestDbContext>>
    >();

    protected EntityFrameworkCoreStorageTests(
        Func<TestDbContext> contextFactory,
        EntityFrameworkCoreJobStorageOptions? options = null
    )
    {
        _clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        _dbContextFactory = contextFactory;
        _storageFactory = context => new EntityFrameworkCoreStorage<TestDbContext>(
            context,
            options ?? new EntityFrameworkCoreJobStorageOptions(),
            _logger,
            _clock
        );
    }

    [Fact]
    public async Task InsertAsync_WhenValidJob_ShouldInsertJob()
    {
        // Arrange
        var now = _clock.UtcNow;
        var scheduledAt = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds()).AddMilliseconds(125);
        var job = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Hello, World!" }""",
            now,
            scheduledAt
        );

        // Act
        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);
        var jobId = await storage.InsertAsync(job, CancellationToken.None);

        // Assert
        jobId.Should().NotBeEmpty();
        jobId.Should().Be(job.Id);
        var persisted = await dbContext
            .Set<AtomizerJobEntity>()
            .AsNoTracking()
            .SingleAsync(j => j.Id == jobId, TestContext.Current.CancellationToken);
        persisted.ScheduledAt.Should().Be(scheduledAt);
    }

    [Fact]
    public async Task InsertAsync_WhenInsertingFirstJobsConcurrently_ShouldAssignDistinctPartitionSequences()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var now = _clock.UtcNow;
        var jobs = Enumerable
            .Range(1, 4)
            .Select(_ =>
                AtomizerJob.Create(
                    QueueKey.Default,
                    typeof(WriteLineMessage),
                    "{}",
                    now,
                    now,
                    partitionKey: new PartitionKey("concurrent")
                )
            )
            .ToArray();

        await Task.WhenAll(
            jobs.Select(async job =>
            {
                await using var context = _dbContextFactory();
                await _storageFactory(context).InsertWithLeaseAsync(job, cancellationToken);
            })
        );

        jobs.Select(job => job.SequenceNumber).Should().BeEquivalentTo(new long?[] { 1, 2, 3, 4 });
    }

    [Fact]
    public async Task InsertAsync_WhenJobWithIdempotencyKeyExists_ShouldNotInsertDuplicateJob()
    {
        // Arrange
        var now = _clock.UtcNow;
        var idempotencyKey = "unique-key";
        var job1 = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "First Job" }""",
            now,
            now,
            idempotencyKey: idempotencyKey
        );
        var job2 = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Second Job" }""",
            now,
            now,
            idempotencyKey: idempotencyKey
        );

        // Act
        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);
        var jobId1 = await storage.InsertAsync(job1, CancellationToken.None);
        var jobId2 = await storage.InsertAsync(job2, CancellationToken.None);
        var jobsInDb = await dbContext.Set<AtomizerJobEntity>().ToListAsync(TestContext.Current.CancellationToken);

        // Assert
        jobId1.Should().Be(job1.Id);
        jobId2.Should().Be(jobId1); // Should return the same ID as the first job
        jobsInDb.Should().HaveCount(1); // Only one job should be
        jobsInDb[0].Payload.Should().Be("""{ "message": "First Job" }""");

        var map = () => jobsInDb[0].ToAtomizerJob();
        map.Should().NotThrow();
    }

    [Fact]
    public async Task UpdateJobsAsync_WhenJobsExist_ShouldUpdateJobs()
    {
        // Arrange
        var now = _clock.UtcNow;
        var job1 = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Job 1" }""",
            now,
            now
        );
        var job2 = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Job 2" }""",
            now,
            now
        );
        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);
        await storage.InsertAsync(job1, CancellationToken.None);
        await storage.InsertAsync(job2, CancellationToken.None);

        dbContext.ChangeTracker.Clear();

        // Act
        job1.Lease(FakeDataFactory.LeaseToken(), _clock.UtcNow, TimeSpan.FromMinutes(10));
        job2.Lease(FakeDataFactory.LeaseToken(), _clock.UtcNow, TimeSpan.FromMinutes(10));
        job1.MarkAsCompleted(_clock.UtcNow);
        job2.MarkAsFailed(_clock.UtcNow);
        await storage.UpdateJobsAsync(new[] { job1, job2 }, CancellationToken.None);
        var updatedJobEntities = await dbContext
            .Set<AtomizerJobEntity>()
            .Where(j => j.Id == job1.Id || j.Id == job2.Id)
            .ToListAsync(TestContext.Current.CancellationToken);

        // Assert
        updatedJobEntities.Should().HaveCount(2);

        var updatedJob1 = updatedJobEntities.First(j => j.Id == job1.Id);
        updatedJob1.Status.Should().Be(AtomizerEntityJobStatus.Completed);

        var updatedJob2 = updatedJobEntities.First(j => j.Id == job2.Id);
        updatedJob2.Status.Should().Be(AtomizerEntityJobStatus.Failed);

        var map1 = () => updatedJob1.ToAtomizerJob();
        map1.Should().NotThrow();

        var map2 = () => updatedJob2.ToAtomizerJob();
        map2.Should().NotThrow();
    }

    [Fact]
    public async Task UpdateJobsAsync_WhenJobHasNewErrors_ShouldPersistErrorsWithoutConcurrencyException()
    {
        // Arrange
        var now = _clock.UtcNow;
        var job = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Failing Job" }""",
            now,
            now,
            retryStrategy: RetryStrategy.Intervals(new[] { TimeSpan.FromSeconds(10) })
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);
        await storage.InsertAsync(job, CancellationToken.None);
        dbContext.ChangeTracker.Clear();

        job.Lease(FakeDataFactory.LeaseToken(), now, TimeSpan.FromMinutes(10));
        job.Attempt();
        job.Errors.Add(AtomizerJobError.Create(job.Id, now, job.Attempts, new InvalidOperationException("boom"), null));
        job.Reschedule(now.AddSeconds(10), now);

        // Act — must not throw DbUpdateConcurrencyException
        var act = async () => await storage.UpdateJobsAsync([job], CancellationToken.None);
        await act.Should().NotThrowAsync();

        // Assert — error was persisted
        var errors = await dbContext
            .Set<AtomizerJobErrorEntity>()
            .Where(e => e.JobId == job.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        errors.Should().ContainSingle();
        errors[0].ErrorMessage.Should().Contain("boom");
    }

    [Fact]
    public async Task GetDueJobsAsync_WhenDueJobsExist_ShouldReturnDueJobs()
    {
        // Arrange
        var now = _clock.UtcNow;
        var pastTime = now.AddMinutes(-10);
        var futureTime = now.AddMinutes(10);

        var dueJob1 = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Due Job 1" }""",
            pastTime,
            pastTime
        );
        var dueJob2 = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Due Job 2" }""",
            pastTime,
            pastTime
        );
        var notDueJob = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Not Due Job" }""",
            futureTime,
            futureTime
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);
        await storage.InsertAsync(dueJob1, CancellationToken.None);
        await storage.InsertAsync(dueJob2, CancellationToken.None);
        await storage.InsertAsync(notDueJob, CancellationToken.None);

        dbContext.ChangeTracker.Clear();

        // Act
        var dueJobs = await storage.GetDueJobsAsync(QueueKey.Default, now, 10, CancellationToken.None);

        // Assert
        dueJobs.Should().HaveCount(2);
        dueJobs.Should().Contain(j => j.Id == dueJob1.Id);
        dueJobs.Should().Contain(j => j.Id == dueJob2.Id);
        dueJobs.Should().NotContain(j => j.Id == notDueJob.Id);
    }

    [Fact]
    public async Task GetDueJobsAsync_WhenAnotherTransactionLocksAJob_ShouldReturnOnlyUnlockedJobs()
    {
        // Arrange
        var now = _clock.UtcNow;
        var pastTime = now.AddMinutes(-10);

        var dueJob1 = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Due Job 1" }""",
            pastTime,
            pastTime
        );
        var dueJob2 = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Due Job 2" }""",
            pastTime,
            pastTime
        );

        await using var dbContext1 = _dbContextFactory();

        var storage1 = _storageFactory(dbContext1);

        await using var dbContext2 = _dbContextFactory();
        var storage2 = _storageFactory(dbContext2);

        await storage1.InsertAsync(dueJob1, CancellationToken.None);
        await storage2.InsertAsync(dueJob2, CancellationToken.None);

        var cancellationToken = TestContext.Current.CancellationToken;
        await using var transaction = await dbContext1.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await dbContext1
            .Set<AtomizerJobEntity>()
            .Where(job => job.Id == dueJob1.Id)
            .ForUpdate(LockBehavior.SkipLocked)
            .SingleAsync(cancellationToken);

        var dueJobs = await storage2.ExecuteInLeaseAsync(
            QueueKey.Default,
            ct => storage2.GetDueJobsAsync(QueueKey.Default, now, 10, ct),
            cancellationToken
        );

        dueJobs.Should().ContainSingle().Which.Id.Should().Be(dueJob2.Id);
    }

    [Fact]
    public async Task GetDueJobsAsync_WhenNoDueJobsExist_ShouldReturnEmptyList()
    {
        // Arrange
        var now = _clock.UtcNow;
        var futureTime = now.AddMinutes(10);

        var notDueJob = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Not Due Job" }""",
            futureTime,
            futureTime
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);

        await storage.InsertAsync(notDueJob, CancellationToken.None);

        dbContext.ChangeTracker.Clear();

        // Act
        var dueJobs = await storage.GetDueJobsAsync(QueueKey.Default, now, 10, CancellationToken.None);

        // Assert
        dueJobs.Should().BeEmpty();
    }

    [Fact]
    public async Task ReleaseLeasedJobsAsync_WhenLeasedJobsExist_ShouldReleaseJobs()
    {
        // Arrange
        var now = _clock.UtcNow;
        var job = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Leased Job" }""",
            now,
            now
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);

        await storage.InsertAsync(job, CancellationToken.None);

        var leaseToken = FakeDataFactory.LeaseToken();

        dbContext.ChangeTracker.Clear();

        // Simulate leasing the job
        job.Lease(leaseToken, _clock.UtcNow, TimeSpan.FromMinutes(2));
        await storage.UpdateJobsAsync([job], CancellationToken.None);

        dbContext.ChangeTracker.Clear();

        // Act
        await storage.ReleaseLeasedAsync(leaseToken, _clock.UtcNow, CancellationToken.None);
        var releasedJobEntity = await dbContext
            .Set<AtomizerJobEntity>()
            .FirstOrDefaultAsync(j => j.Id == job.Id, TestContext.Current.CancellationToken);

        // Assert
        releasedJobEntity.Should().NotBeNull();
        releasedJobEntity.Status.Should().Be(AtomizerEntityJobStatus.Pending);
        releasedJobEntity.LeaseToken.Should().BeNull();
        releasedJobEntity.VisibleAt.Should().BeNull();
    }

    [Fact]
    public async Task ReleaseLeasedJobsAsync_WhenNoLeasedJobsExist_ShouldNotThrow()
    {
        // Arrange
        var leaseToken = FakeDataFactory.LeaseToken();

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);

        // Act
        var act = async () => await storage.ReleaseLeasedAsync(leaseToken, _clock.UtcNow, CancellationToken.None);

        // Assert
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task GetDueSchedulesAsync_WhenDueSchedulesExist_ShouldReturnDueSchedules()
    {
        // Arrange
        var now = _clock.UtcNow;
        var pastTime = now.AddMinutes(-10);
        var futureTime = now.AddMinutes(10);

        var dueSchedule1 = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-1"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Due Schedule 1" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            pastTime
        );
        var dueSchedule2 = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-2"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Due Schedule 2" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            pastTime
        );
        var notDueSchedule = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-3"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Not Due Schedule" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            futureTime
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);

        await storage.UpsertScheduleAsync(dueSchedule1, CancellationToken.None);
        await storage.UpsertScheduleAsync(dueSchedule2, CancellationToken.None);
        await storage.UpsertScheduleAsync(notDueSchedule, CancellationToken.None);

        dbContext.ChangeTracker.Clear();

        // Act
        var dueSchedules = await storage.GetDueSchedulesAsync(now.AddMinutes(1), CancellationToken.None);

        // Assert
        dueSchedules.Should().HaveCount(2);
        dueSchedules.Should().Contain(s => s.Id == dueSchedule1.Id);
        dueSchedules.Should().Contain(s => s.Id == dueSchedule2.Id);
        dueSchedules.Should().NotContain(s => s.Id == notDueSchedule.Id);
    }

    [Fact]
    public async Task GetDueSchedulesAsync_WhenNoDueSchedulesExist_ShouldReturnEmptyList()
    {
        // Arrange
        var now = _clock.UtcNow;
        var futureTime = now.AddMinutes(10);

        var notDueSchedule = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-1"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Not Due Schedule" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            futureTime
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);

        await storage.UpsertScheduleAsync(notDueSchedule, CancellationToken.None);

        dbContext.ChangeTracker.Clear();

        // Act
        var dueSchedules = await storage.GetDueSchedulesAsync(now, CancellationToken.None);

        // Assert
        dueSchedules.Should().BeEmpty();
    }

    [Fact]
    public async Task GetDueSchedulesAsync_WhenAScheduleWriteHoldsARowLock_ShouldReturnOnlyUnlockedSchedules()
    {
        // Arrange
        var now = _clock.UtcNow;
        var pastTime = now.AddMinutes(-10);

        var dueSchedule1 = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-1"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Due Schedule 1" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            pastTime
        );
        var dueSchedule2 = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-2"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Due Schedule 2" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            pastTime
        );

        await using var dbContext1 = _dbContextFactory();

        var storage1 = _storageFactory(dbContext1);

        await using var dbContext2 = _dbContextFactory();
        var storage2 = _storageFactory(dbContext2);

        var cancellationToken = TestContext.Current.CancellationToken;
        var lockedScheduleId = await storage1.UpsertScheduleAsync(dueSchedule1, cancellationToken);
        var unlockedScheduleId = await storage2.UpsertScheduleAsync(dueSchedule2, cancellationToken);

        var dueSchedules = await storage1.ExecuteInWriteLeaseAsync(
            QueueKey.Scheduler,
            async ct =>
            {
                var schedule = await storage1.GetScheduleForUpdateAsync(lockedScheduleId, ct);
                schedule.Should().NotBeNull();

                return await storage2.ExecuteInLeaseAsync(
                    QueueKey.Scheduler,
                    pollToken => storage2.GetDueSchedulesAsync(now, pollToken),
                    ct
                );
            },
            cancellationToken
        );

        dueSchedules.Should().ContainSingle().Which.Id.Should().Be(unlockedScheduleId);
    }

    [Fact]
    public async Task UpdateSchedulesAsync_WhenSchedulesExist_ShouldUpdateSchedules()
    {
        // Arrange
        var now = _clock.UtcNow;
        var schedule1 = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-1"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Schedule 1" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            now
        );
        var schedule2 = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-2"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Schedule 2" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            now
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);

        await storage.UpsertScheduleAsync(schedule1, CancellationToken.None);
        await storage.UpsertScheduleAsync(schedule2, CancellationToken.None);

        dbContext.ChangeTracker.Clear();

        // Act
        schedule1.Enabled = false;
        schedule2.MaxCatchUp = 10;
        await storage.UpdateSchedulesAsync(new[] { schedule1, schedule2 }, CancellationToken.None);
        var updatedScheduleEntities = await dbContext
            .Set<AtomizerScheduleEntity>()
            .Where(s => s.Id == schedule1.Id || s.Id == schedule2.Id)
            .ToListAsync(TestContext.Current.CancellationToken);

        // Assert
        updatedScheduleEntities.Should().HaveCount(2);

        var updatedSchedule1 = updatedScheduleEntities.First(s => s.Id == schedule1.Id);
        updatedSchedule1.Enabled.Should().BeFalse();

        var updatedSchedule2 = updatedScheduleEntities.First(s => s.Id == schedule2.Id);
        updatedSchedule2.MaxCatchUp.Should().Be(10);

        var map1 = () => updatedSchedule1.ToAtomizerSchedule();
        map1.Should().NotThrow();

        var map2 = () => updatedSchedule2.ToAtomizerSchedule();
        map2.Should().NotThrow();
    }

    [Fact]
    public async Task UpsertScheduleAsync_WhenSameScheduleIsCreatedConcurrently_ShouldReturnOnePersistedId()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var key = new JobKey("concurrent-schedule");
        var now = _clock.UtcNow;

        var ids = await Task.WhenAll(
            Enumerable
                .Range(1, 4)
                .Select(async version =>
                {
                    await using var context = _dbContextFactory();
                    var schedule = AtomizerSchedule.Create(
                        key,
                        QueueKey.Default,
                        typeof(WriteLineMessage),
                        $"{{\"version\":{version}}}",
                        Schedule.Every().Minute(),
                        TimeZoneInfo.Utc,
                        now
                    );

                    var storage = _storageFactory(context);
                    return await storage.ExecuteScheduleWriteAsync(
                        ct => storage.UpsertScheduleAsync(schedule, ct),
                        cancellationToken
                    );
                })
        );

        await using var verification = _dbContextFactory();
        var persisted = await verification
            .Set<AtomizerScheduleEntity>()
            .SingleAsync(schedule => schedule.JobKey == key.ToString(), cancellationToken);
        ids.Should().OnlyContain(id => id == persisted.Id);
    }

    [Fact]
    public async Task UpsertScheduleAsync_WhenScheduleDoesNotExist_ShouldInsertSchedule()
    {
        // Arrange
        var now = _clock.UtcNow;
        var schedule = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-1"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "New Schedule" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            now,
            partitionKey: new PartitionKey("scheduled-partition")
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);

        // Act
        var scheduleId = await storage.UpsertScheduleAsync(schedule, CancellationToken.None);
        var insertedScheduleEntity = await dbContext
            .Set<AtomizerScheduleEntity>()
            .FirstOrDefaultAsync(s => s.Id == scheduleId, TestContext.Current.CancellationToken);

        // Assert
        scheduleId.Should().Be(schedule.Id);
        insertedScheduleEntity.Should().NotBeNull();
        insertedScheduleEntity.JobKey.Should().Be(schedule.JobKey);
        insertedScheduleEntity.Payload.Should().Be(schedule.Payload);
        insertedScheduleEntity.PartitionKey.Should().Be("scheduled-partition");

        var map = () => insertedScheduleEntity.ToAtomizerSchedule();
        map.Should().NotThrow();
        insertedScheduleEntity.ToAtomizerSchedule().PartitionKey.Should().Be(schedule.PartitionKey);
    }

    [Fact]
    public async Task UpsertScheduleAsync_WhenScheduleExistsAndNewObjectUsed_ShouldReturnPersistedId()
    {
        // Arrange — insert an initial schedule and capture the persisted Id
        var now = _clock.UtcNow;
        var jobKey = new JobKey("WriteLineMessage-upsert-id");
        var original = AtomizerSchedule.Create(
            jobKey,
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Original" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            now
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);

        var persistedId = await storage.UpsertScheduleAsync(original, CancellationToken.None);
        dbContext.ChangeTracker.Clear();

        // Create a brand-new AtomizerSchedule with the same JobKey — it has a different Id
        var updated = AtomizerSchedule.Create(
            jobKey,
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Updated" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            now
        );
        updated.Id.Should().NotBe(persistedId, "sanity: new object must have a different Id");

        // Act
        var returnedId = await storage.UpsertScheduleAsync(updated, CancellationToken.None);

        // Assert — returned Id must be the original persisted row's Id, not the new object's Id
        returnedId.Should().Be(persistedId, "upsert on conflict must return the existing row Id");
        returnedId.Should().NotBe(updated.Id);
    }

    [Fact]
    public async Task UpsertScheduleAsync_WhenScheduleExists_ShouldUpdateSchedule()
    {
        // Arrange
        var now = _clock.UtcNow;
        var schedule = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-1"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Initial Schedule" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            now
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);

        await storage.UpsertScheduleAsync(schedule, CancellationToken.None);

        dbContext.ChangeTracker.Clear();

        // Act
        schedule.Payload = """{ "message": "Updated Schedule" }""";
        schedule.PartitionKey = new PartitionKey("updated-partition");
        var scheduleId = await storage.UpsertScheduleAsync(schedule, CancellationToken.None);
        var updatedScheduleEntity = await dbContext
            .Set<AtomizerScheduleEntity>()
            .FirstOrDefaultAsync(s => s.Id == scheduleId, TestContext.Current.CancellationToken);

        // Assert
        scheduleId.Should().Be(schedule.Id);
        updatedScheduleEntity.Should().NotBeNull();
        updatedScheduleEntity.Payload.Should().Be("""{ "message": "Updated Schedule" }""");
        updatedScheduleEntity.PartitionKey.Should().Be("updated-partition");

        var map = () => updatedScheduleEntity.ToAtomizerSchedule();
        map.Should().NotThrow();
        updatedScheduleEntity.ToAtomizerSchedule().PartitionKey.Should().Be(schedule.PartitionKey);
    }

    [Fact]
    public async Task UpsertScheduleAsync_WhenScheduleExists_ShouldPreserveOperationalState()
    {
        // Arrange
        var now = _clock.UtcNow;
        var schedule = AtomizerSchedule.Create(
            new JobKey("WriteLineMessage-preserve-state"),
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Initial Schedule" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            now,
            enabled: true
        );

        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);

        await storage.UpsertScheduleAsync(schedule, CancellationToken.None);
        schedule.Disable(now.AddMinutes(1));
        schedule.NextRunAt = now.AddHours(-1);
        schedule.LastEnqueueAt = now.AddHours(-2);
        await storage.UpdateSchedulesAsync([schedule], CancellationToken.None);

        dbContext.ChangeTracker.Clear();

        var originalState = await dbContext
            .Set<AtomizerScheduleEntity>()
            .AsNoTracking()
            .SingleAsync(s => s.Id == schedule.Id, TestContext.Current.CancellationToken);

        var registration = AtomizerSchedule.Create(
            schedule.JobKey,
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Updated Schedule" }""",
            Schedule.Every().Minute(),
            TimeZoneInfo.Utc,
            now.AddHours(1),
            enabled: true
        );

        // Act
        var scheduleId = await storage.UpsertScheduleAsync(registration, CancellationToken.None);
        var updatedScheduleEntity = await dbContext
            .Set<AtomizerScheduleEntity>()
            .FirstOrDefaultAsync(s => s.Id == scheduleId, TestContext.Current.CancellationToken);

        // Assert
        scheduleId.Should().Be(schedule.Id);
        updatedScheduleEntity.Should().NotBeNull();
        updatedScheduleEntity.Enabled.Should().BeFalse();
        updatedScheduleEntity.NextRunAt.Should().Be(originalState.NextRunAt);
        updatedScheduleEntity.LastEnqueueAt.Should().Be(originalState.LastEnqueueAt);
        updatedScheduleEntity.Payload.Should().Be("""{ "message": "Updated Schedule" }""");
    }

    [Fact]
    public async Task HeartbeatUpsert_WhenRepeated_ShouldPersistSingleActiveServerRecord()
    {
        // Arrange
        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);
        var first = _clock.UtcNow.AddMinutes(-1);
        var second = _clock.UtcNow;

        // Act
        await storage.UpsertHeartbeatAsync(
            new AtomizerActiveServer { InstanceId = "server-a", LastHeartbeatAt = first },
            CancellationToken.None
        );
        await storage.UpsertHeartbeatAsync(
            new AtomizerActiveServer { InstanceId = "server-a", LastHeartbeatAt = second },
            CancellationToken.None
        );

        // Assert
        var heartbeats = await dbContext
            .Set<AtomizerActiveServerEntity>()
            .ToListAsync(TestContext.Current.CancellationToken);
        heartbeats.Should().ContainSingle(server => server.InstanceId == "server-a");
        heartbeats.Single().LastHeartbeatAt.Should().Be(second);
    }

    [Fact]
    public async Task TryRecoverStaleServerAsync_WhenServerIsStale_ShouldReleaseMatchingJobsAndRemoveHeartbeat()
    {
        // Arrange
        await using var dbContext = _dbContextFactory();
        var storage = _storageFactory(dbContext);
        var now = _clock.UtcNow;
        var staleBefore = now.AddMinutes(-2);
        const string staleInstanceId = "server-a";

        var matchingJob = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Matching Job" }""",
            now,
            now
        );
        var otherServerJob = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Other Server Job" }""",
            now,
            now
        );
        var prefixCollisionJob = AtomizerJob.Create(
            QueueKey.Default,
            typeof(WriteLineMessage),
            """{ "message": "Prefix Collision Job" }""",
            now,
            now
        );

        await storage.InsertAsync(matchingJob, CancellationToken.None);
        await storage.InsertAsync(otherServerJob, CancellationToken.None);
        await storage.InsertAsync(prefixCollisionJob, CancellationToken.None);

        matchingJob.Lease(
            new LeaseToken($"{staleInstanceId}:*:{QueueKey.Default}:*:matching"),
            now,
            TimeSpan.FromMinutes(30)
        );
        otherServerJob.Lease(new LeaseToken($"server-b:*:{QueueKey.Default}:*:other"), now, TimeSpan.FromMinutes(30));
        prefixCollisionJob.Lease(
            new LeaseToken($"{staleInstanceId}-extra:*:{QueueKey.Default}:*:collision"),
            now,
            TimeSpan.FromMinutes(30)
        );

        dbContext.ChangeTracker.Clear();
        await storage.UpdateJobsAsync([matchingJob, otherServerJob, prefixCollisionJob], CancellationToken.None);

        await storage.UpsertHeartbeatAsync(
            new AtomizerActiveServer { InstanceId = staleInstanceId, LastHeartbeatAt = now.AddMinutes(-10) },
            CancellationToken.None
        );

        dbContext.ChangeTracker.Clear();

        // Act
        var result = await storage.TryRecoverStaleServerAsync(
            staleInstanceId,
            staleBefore,
            now,
            CancellationToken.None
        );

        // Assert
        result.Should().BeEquivalentTo(new AtomizerHeartbeatRecoveryResult(staleInstanceId, true, 1));

        var jobs = await dbContext
            .Set<AtomizerJobEntity>()
            .Where(job => job.Id == matchingJob.Id || job.Id == otherServerJob.Id || job.Id == prefixCollisionJob.Id)
            .ToListAsync(TestContext.Current.CancellationToken);

        var recoveredJob = jobs.Single(job => job.Id == matchingJob.Id);
        recoveredJob.Status.Should().Be(AtomizerEntityJobStatus.Pending);
        recoveredJob.LeaseToken.Should().BeNull();
        recoveredJob.VisibleAt.Should().BeNull();

        jobs.Single(job => job.Id == otherServerJob.Id).Status.Should().Be(AtomizerEntityJobStatus.Processing);
        jobs.Single(job => job.Id == prefixCollisionJob.Id).Status.Should().Be(AtomizerEntityJobStatus.Processing);

        var heartbeats = await dbContext
            .Set<AtomizerActiveServerEntity>()
            .ToListAsync(TestContext.Current.CancellationToken);
        heartbeats.Should().NotContain(server => server.InstanceId == staleInstanceId);
    }

    public async ValueTask DisposeAsync()
    {
        await using var dbContext = _dbContextFactory();
        await StorageTestCleanup.ClearAsync(dbContext, TestContext.Current.CancellationToken);
    }

    public ValueTask InitializeAsync()
    {
        return ValueTask.CompletedTask;
    }
}

// ---- Executors per provider (fixtures provide the concrete DbContext) ----

[Collection(nameof(PostgreSqlDatabaseFixture))]
public class PostgreSqlStorageTestsExecutor(PostgreSqlDatabaseFixture fixture)
    : EntityFrameworkCoreStorageTests(fixture.CreateNewDbContext);

[Collection(nameof(MySqlDatabaseFixture))]
public class MySqlStorageTestsExecutor(MySqlDatabaseFixture fixture)
    : EntityFrameworkCoreStorageTests(fixture.CreateNewDbContext);

[Collection(nameof(SqlServerDatabaseFixture))]
public class SqlServerStorageTestsExecutor(SqlServerDatabaseFixture fixture)
    : EntityFrameworkCoreStorageTests(fixture.CreateNewDbContext);

[Collection(nameof(MySqlDatabaseFixture))]
public class OracleMySqlStorageTestsExecutor(MySqlDatabaseFixture fixture)
    : EntityFrameworkCoreStorageTests(fixture.CreateOracleDbContext);
