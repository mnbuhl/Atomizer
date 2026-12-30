using System.Data;
using Atomizer.Abstractions;
using Atomizer.Core;
using Atomizer.EntityFrameworkCore.Entities;
using EntityFrameworkCore.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Atomizer.EntityFrameworkCore.Storage;

internal sealed class EntityFrameworkCoreStorage<TDbContext> : IAtomizerStorage
    where TDbContext : DbContext
{
    private readonly TDbContext _dbContext;
    private readonly DbContextOptions _lockingOptions;
    private readonly EntityFrameworkCoreJobStorageOptions _options;
    private readonly ILogger<EntityFrameworkCoreStorage<TDbContext>> _logger;
    private readonly IAtomizerClock _clock;

    private DbSet<AtomizerJobEntity> JobEntities => _dbContext.Set<AtomizerJobEntity>();
    private DbSet<AtomizerJobErrorEntity> JobErrorEntities => _dbContext.Set<AtomizerJobErrorEntity>();
    private DbSet<AtomizerScheduleEntity> ScheduleEntities => _dbContext.Set<AtomizerScheduleEntity>();
    private DbSet<AtomizerActiveServerEntity> ActiveServerEntities => _dbContext.Set<AtomizerActiveServerEntity>();

    public EntityFrameworkCoreStorage(
        TDbContext dbContext,
        EntityFrameworkCoreJobStorageOptions options,
        ILogger<EntityFrameworkCoreStorage<TDbContext>> logger,
        IAtomizerClock clock
    )
    {
        _dbContext = dbContext;
        _options = options;
        _logger = logger;
        _clock = clock;
        _lockingOptions = LockingDbContextOptions.Create(dbContext);
    }

    private DbContext CreateLockingContext()
    {
        var context = new DbContext(_lockingOptions);
        context.Database.SetDbConnection(_dbContext.Database.GetDbConnection());
        return context;
    }

    public async Task UpsertHeartbeatAsync(AtomizerActiveServer server, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var existing = await ActiveServerEntities.FindAsync(new object[] { server.InstanceId }, cancellationToken);
        if (existing is null)
        {
            ActiveServerEntities.Add(server.ToEntity());
        }
        else
        {
            existing.LastHeartbeatAt = server.LastHeartbeatAt;
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AtomizerActiveServer>> GetStaleServersAsync(
        DateTimeOffset staleBefore,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await ActiveServerEntities
            .AsNoTracking()
            .Where(server => server.LastHeartbeatAt < staleBefore)
            .OrderBy(server => server.LastHeartbeatAt)
            .Select(server => new AtomizerActiveServer
            {
                InstanceId = server.InstanceId,
                LastHeartbeatAt = server.LastHeartbeatAt,
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<AtomizerHeartbeatRecoveryResult> TryRecoverStaleServerAsync(
        string instanceId,
        DateTimeOffset staleBefore,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        var server = await ActiveServerEntities
            .Where(activeServer => activeServer.InstanceId == instanceId && activeServer.LastHeartbeatAt < staleBefore)
            .FirstOrDefaultAsync(cancellationToken);

        if (server is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return AtomizerHeartbeatRecoveryResult.NotRecovered(instanceId);
        }

        ActiveServerEntities.Remove(server);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(cancellationToken);
            return AtomizerHeartbeatRecoveryResult.NotRecovered(instanceId);
        }

        var tokenPrefix = instanceId + LeaseToken.Delimiter;
        var jobs = await JobEntities
            .Where(job =>
                job.Status == AtomizerEntityJobStatus.Processing
                && job.LeaseToken != null
                && job.LeaseToken.StartsWith(tokenPrefix)
            )
            .ToListAsync(cancellationToken);

        foreach (var job in jobs)
        {
            job.Status = AtomizerEntityJobStatus.Pending;
            job.LeaseToken = null;
            job.VisibleAt = null;
            job.UpdatedAt = now;
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new AtomizerHeartbeatRecoveryResult(instanceId, true, jobs.Count);
    }

    public async Task RemoveHeartbeatAsync(string instanceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var server = await ActiveServerEntities.FindAsync(new object[] { instanceId }, cancellationToken);
        if (server is null)
        {
            return;
        }

        ActiveServerEntities.Remove(server);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<Guid> InsertAsync(AtomizerJob job, CancellationToken cancellationToken)
    {
        var entity = job.PartitionKey is null
            ? await InsertJobAsync(job, cancellationToken)
            : await ExecuteInLeaseAsync("partition-sequences", ct => InsertJobAsync(job, ct), cancellationToken);
        job.SequenceNumber = entity.SequenceNumber;
        return entity.Id;
    }

    private async Task<AtomizerJobEntity> InsertJobAsync(AtomizerJob job, CancellationToken cancellationToken)
    {
        if (job.IdempotencyKey is not null)
        {
            var existing = await JobEntities
                .AsNoTracking()
                .FirstOrDefaultAsync(j => j.IdempotencyKey == job.IdempotencyKey, cancellationToken);

            if (existing is not null)
            {
                _logger.LogDebug(
                    "Job with idempotency key {IdempotencyKey} already exists with ID {JobId}",
                    job.IdempotencyKey,
                    existing.Id
                );
                return existing;
            }
        }

        var entity = job.ToEntity();
        if (entity.PartitionKey is not null)
        {
            var maxSequence = await JobEntities
                .Where(j => j.QueueKey == entity.QueueKey && j.PartitionKey == entity.PartitionKey)
                .MaxAsync(j => j.SequenceNumber, cancellationToken);
            entity.SequenceNumber = checked((maxSequence ?? 0) + 1);
        }

        JobEntities.Add(entity);
        await _dbContext.SaveChangesAsync(cancellationToken);
        return entity;
    }

    public async Task UpdateJobsAsync(IEnumerable<AtomizerJob> jobs, CancellationToken cancellationToken)
    {
        try
        {
            // Clear the change tracker before attaching updated entities to avoid
            // InvalidOperationException when the same entities were previously
            // tracked by InsertAsync (or a prior UpdateJobsAsync call) on this context.
            _dbContext.ChangeTracker.Clear();

            var newErrors = new List<AtomizerJobErrorEntity>();
            var jobEntities = jobs.Select(j =>
                {
                    var entity = j.ToEntity();
                    // Errors loaded via GetDueJobsAsync are always empty (no .Include); any errors
                    // present here are new records added by HandleFailureAsync that have never been
                    // persisted. UpdateRange would mark them Modified (not Added), producing a
                    // zero-row UPDATE and a DbUpdateConcurrencyException. Extract them first so
                    // they can be inserted via AddRange instead.
                    newErrors.AddRange(entity.Errors);
                    entity.Errors = [];
                    return entity;
                })
                .ToList();

            JobEntities.UpdateRange(jobEntities);

            if (newErrors.Count > 0)
                JobErrorEntities.AddRange(newErrors);

            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogError(ex, "Failed to update jobs");
            throw;
        }
    }

    public Task<IReadOnlyList<AtomizerJob>> GetDueJobsAsync(
        QueueKey queueKey,
        DateTimeOffset now,
        int batchSize,
        CancellationToken cancellationToken
    ) => QueryInLeaseAsync((context, ct) => GetDueJobsAsync(context, queueKey, now, batchSize, ct), cancellationToken);

    private static async Task<IReadOnlyList<AtomizerJob>> GetDueJobsAsync(
        DbContext lockingContext,
        QueueKey queueKey,
        DateTimeOffset now,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        var queueJobs = lockingContext.Set<AtomizerJobEntity>().Where(job => job.QueueKey == queueKey.Key);
        var dueJobs = queueJobs.Where(job =>
            (
                job.Status == AtomizerEntityJobStatus.Pending
                && (job.VisibleAt == null || job.VisibleAt <= now)
                && job.ScheduledAt <= now
            ) || (job.Status == AtomizerEntityJobStatus.Processing && job.VisibleAt <= now)
        );
        var blockedJobs = queueJobs.Where(job =>
            job.Status == AtomizerEntityJobStatus.Processing
            || (job.Status == AtomizerEntityJobStatus.Pending && job.Attempts > 0)
        );

        var orderedPartitionJobs = dueJobs
            .OrderBy(job => job.SequenceNumber)
            .ThenBy(job => job.ScheduledAt)
            .ThenBy(job => job.CreatedAt);
        var eligibleJobs = dueJobs
            .Where(job =>
                job.PartitionKey == null || !blockedJobs.Any(blocked => blocked.PartitionKey == job.PartitionKey)
            )
            .OrderBy(job =>
                job.PartitionKey == null
                    ? job.ScheduledAt
                    : orderedPartitionJobs
                        .Where(head => head.PartitionKey == job.PartitionKey)
                        .Select(head => (DateTimeOffset?)head.ScheduledAt)
                        .FirstOrDefault()
            )
            .ThenBy(job =>
                job.PartitionKey == null
                    ? job.CreatedAt
                    : orderedPartitionJobs
                        .Where(head => head.PartitionKey == job.PartitionKey)
                        .Select(head => (DateTimeOffset?)head.CreatedAt)
                        .FirstOrDefault()
            )
            .ThenBy(job => job.PartitionKey)
            .ThenBy(job => job.SequenceNumber)
            .ThenBy(job => job.ScheduledAt)
            .ThenBy(job => job.Id);

        var entities = await eligibleJobs
            .AsNoTracking()
            .Take(batchSize)
            .ForUpdate(LockBehavior.SkipLocked)
            .ToListAsync(cancellationToken);

        return entities.Select(job => job.ToAtomizerJob()).ToList();
    }

    public Task<int> ReleaseLeasedAsync(
        LeaseToken leaseToken,
        DateTimeOffset now,
        CancellationToken cancellationToken
    ) =>
        JobEntities
            .Where(job => job.LeaseToken == leaseToken.Token && job.Status == AtomizerEntityJobStatus.Processing)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(job => job.Status, AtomizerEntityJobStatus.Pending)
                        .SetProperty(job => job.LeaseToken, (string?)null)
                        .SetProperty(job => job.VisibleAt, (DateTimeOffset?)null)
                        .SetProperty(job => job.UpdatedAt, now),
                cancellationToken
            );

    public Task<Guid> UpsertScheduleAsync(AtomizerSchedule schedule, CancellationToken cancellationToken) =>
        ExecuteInLeaseAsync("schedule-upserts", ct => UpsertScheduleInLeaseAsync(schedule, ct), cancellationToken);

    private async Task<Guid> UpsertScheduleInLeaseAsync(AtomizerSchedule schedule, CancellationToken cancellationToken)
    {
        var entity = schedule.ToEntity();
        var now = _clock.UtcNow;

        var existingId = await QueryInLeaseAsync(
            (context, ct) =>
                context
                    .Set<AtomizerScheduleEntity>()
                    .Where(s => s.JobKey == entity.JobKey)
                    .ForUpdate()
                    .Select(s => (Guid?)s.Id)
                    .SingleOrDefaultAsync(ct),
            cancellationToken
        );

        if (existingId is null)
        {
            entity.UpdatedAt = now;
            ScheduleEntities.Add(entity);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        else
        {
            await ScheduleEntities
                .Where(s => s.Id == existingId.Value)
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(s => s.QueueKey, entity.QueueKey)
                            .SetProperty(s => s.PayloadType, entity.PayloadType)
                            .SetProperty(s => s.Payload, entity.Payload)
                            .SetProperty(s => s.Schedule, entity.Schedule)
                            .SetProperty(s => s.TimeZone, entity.TimeZone)
                            .SetProperty(s => s.MisfirePolicy, entity.MisfirePolicy)
                            .SetProperty(s => s.MaxCatchUp, entity.MaxCatchUp)
                            .SetProperty(s => s.PartitionKey, entity.PartitionKey)
                            .SetProperty(s => s.RetryIntervals, entity.RetryIntervals)
                            .SetProperty(s => s.UpdatedAt, now),
                    cancellationToken
                );
        }

        return existingId ?? entity.Id;
    }

    public async Task<bool> DeleteScheduleAsync(JobKey jobKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var entity = await ScheduleEntities.FirstOrDefaultAsync(s => s.JobKey == jobKey.ToString(), cancellationToken);
        if (entity is null)
        {
            return false;
        }

        ScheduleEntities.Remove(entity);
        await _dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task UpdateSchedulesAsync(IEnumerable<AtomizerSchedule> schedules, CancellationToken cancellationToken)
    {
        try
        {
            // Clear the change tracker before attaching updated entities to avoid
            // InvalidOperationException when the same entities were previously
            // tracked by UpsertScheduleAsync (or a prior UpdateSchedulesAsync call) on this context.
            _dbContext.ChangeTracker.Clear();
            ScheduleEntities.UpdateRange(schedules.Select(s => s.ToEntity()));
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogError(ex, "Failed to update schedules");
            throw;
        }
    }

    public Task<IReadOnlyList<AtomizerSchedule>> GetDueSchedulesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken
    ) =>
        QueryInLeaseAsync<IReadOnlyList<AtomizerSchedule>>(
            async (context, ct) =>
            {
                var entities = await context
                    .Set<AtomizerScheduleEntity>()
                    .AsNoTracking()
                    .Where(schedule => schedule.Enabled && schedule.NextRunAt <= now)
                    .OrderBy(schedule => schedule.NextRunAt)
                    .ThenBy(schedule => schedule.Id)
                    .ForUpdate(LockBehavior.SkipLocked)
                    .ToListAsync(ct);
                return entities.Select(schedule => schedule.ToAtomizerSchedule()).ToList();
            },
            cancellationToken
        );

    private async Task<TResult> QueryInLeaseAsync<TResult>(
        Func<DbContext, CancellationToken, Task<TResult>> query,
        CancellationToken cancellationToken
    )
    {
        var transaction = _dbContext.Database.CurrentTransaction;
        await using var ownedTransaction = transaction is null
            ? await _dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

        await using var lockingContext = CreateLockingContext();
        await lockingContext.Database.UseTransactionAsync(
            (transaction ?? ownedTransaction!).GetDbTransaction(),
            cancellationToken
        );
        return await query(lockingContext, cancellationToken);
    }

    public async Task<PagedResult<AtomizerJob>> GetJobsAsync(JobQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var take = Math.Min(query.Take, 500);

        var q = ApplyJobQueryFilters(JobEntities.AsNoTracking(), query, includeStatusFilter: true);

        q = q.OrderByDescending(e => e.CreatedAt);

        var total = await q.CountAsync(cancellationToken);

        var entities = await q.Skip(query.Skip).Take(take).Include(e => e.Errors).ToListAsync(cancellationToken);

        return new PagedResult<AtomizerJob>
        {
            Items = entities.Select(e => e.ToAtomizerJob()).ToList(),
            TotalCount = total,
            Skip = query.Skip,
            Take = take,
        };
    }

    public async Task<JobStatusCounts> GetJobStatusCountsAsync(JobQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var q = ApplyJobQueryFilters(JobEntities.AsNoTracking(), query, includeStatusFilter: false);
        var counts = await q.GroupBy(e => e.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        return new JobStatusCounts
        {
            Pending = counts.FirstOrDefault(c => c.Status == AtomizerEntityJobStatus.Pending)?.Count ?? 0,
            Processing = counts.FirstOrDefault(c => c.Status == AtomizerEntityJobStatus.Processing)?.Count ?? 0,
            Completed = counts.FirstOrDefault(c => c.Status == AtomizerEntityJobStatus.Completed)?.Count ?? 0,
            Failed = counts.FirstOrDefault(c => c.Status == AtomizerEntityJobStatus.Failed)?.Count ?? 0,
            Cancelled = counts.FirstOrDefault(c => c.Status == AtomizerEntityJobStatus.Cancelled)?.Count ?? 0,
        };
    }

    private static IQueryable<AtomizerJobEntity> ApplyJobQueryFilters(
        IQueryable<AtomizerJobEntity> q,
        JobQuery query,
        bool includeStatusFilter
    )
    {
        if (includeStatusFilter && query.Statuses is { Count: > 0 })
        {
            var statuses = query.Statuses.Select(s => (AtomizerEntityJobStatus)(int)s).ToList();
            q = q.Where(e => statuses.Contains(e.Status));
        }

        if (query.QueueKey is not null)
            q = q.Where(e => e.QueueKey == query.QueueKey.ToString());

        if (query.PayloadTypeName is not null)
            q = q.Where(e => e.PayloadType.Contains(query.PayloadTypeName));

        if (query.CreatedFromUtc.HasValue)
            q = q.Where(e => e.CreatedAt >= query.CreatedFromUtc.Value);

        if (query.CreatedToUtc.HasValue)
            q = q.Where(e => e.CreatedAt <= query.CreatedToUtc.Value);

        return q;
    }

    public async Task<AtomizerJob?> GetJobByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var entity = await JobEntities
            .AsNoTracking()
            .Include(e => e.Errors)
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);

        return entity?.ToAtomizerJob();
    }

    public Task<int> DeleteExpiredJobsAsync(DateTimeOffset terminalBefore, CancellationToken cancellationToken) =>
        JobEntities
            .Where(job =>
                (job.Status == AtomizerEntityJobStatus.Completed && (job.CompletedAt ?? job.UpdatedAt) < terminalBefore)
                || (job.Status == AtomizerEntityJobStatus.Failed && (job.FailedAt ?? job.UpdatedAt) < terminalBefore)
                || (job.Status == AtomizerEntityJobStatus.Cancelled && job.UpdatedAt < terminalBefore)
            )
            .ExecuteDeleteAsync(cancellationToken);

    public async Task<IReadOnlyList<AtomizerSchedule>> GetSchedulesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var entities = await ScheduleEntities.AsNoTracking().ToListAsync(cancellationToken);

        return entities.Select(e => e.ToAtomizerSchedule()).ToList();
    }

    public async Task<IReadOnlyList<AtomizerActiveServer>> GetActiveServersAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var cutoff = _clock.UtcNow.AddMinutes(-5);

        var entities = await ActiveServerEntities
            .AsNoTracking()
            .Where(e => e.LastHeartbeatAt >= cutoff)
            .ToListAsync(cancellationToken);

        return entities.Select(e => e.ToAtomizerActiveServer()).ToList();
    }

    public async Task<IReadOnlyList<QueueStats>> GetQueueStatsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var stats = await JobEntities
            .AsNoTracking()
            .GroupBy(e => e.QueueKey)
            .Select(g => new
            {
                QueueKey = g.Key,
                Pending = g.Count(e => e.Status == AtomizerEntityJobStatus.Pending),
                Processing = g.Count(e => e.Status == AtomizerEntityJobStatus.Processing),
                Completed = g.Count(e => e.Status == AtomizerEntityJobStatus.Completed),
                Failed = g.Count(e => e.Status == AtomizerEntityJobStatus.Failed),
                Cancelled = g.Count(e => e.Status == AtomizerEntityJobStatus.Cancelled),
            })
            .ToListAsync(cancellationToken);

        return stats
            .Select(s => new QueueStats
            {
                QueueKey = new QueueKey(s.QueueKey),
                Pending = s.Pending,
                Processing = s.Processing,
                Completed = s.Completed,
                Failed = s.Failed,
                Cancelled = s.Cancelled,
            })
            .ToList();
    }

    public async Task<TResult> ExecuteInLeaseAsync<TResult>(
        QueueKey queue,
        Func<CancellationToken, Task<TResult>> callback,
        CancellationToken cancellationToken
    )
    {
        await using var scope = await DatabaseTransactionLeasingScope.StartTransaction(
            _dbContext,
            _options.LockTimeout,
            cancellationToken
        );
        if (!scope.Acquired)
            return default!;

        return await ExecuteInLeaseAsync(scope, callback, cancellationToken);
    }

    public Task ExecuteInLeaseAsync(
        QueueKey queue,
        Func<CancellationToken, Task> callback,
        CancellationToken cancellationToken
    ) =>
        ExecuteInLeaseAsync(
            queue,
            async ct =>
            {
                await callback(ct);
                return ValueTuple.Create();
            },
            cancellationToken
        );

    private async Task<TResult> ExecuteInLeaseAsync<TResult>(
        string operation,
        Func<CancellationToken, Task<TResult>> callback,
        CancellationToken cancellationToken
    )
    {
        await using var lockingContext = CreateLockingContext();

        // One lock per operation protects empty partitions and collation-equivalent keys.
        await using var writeLock = await lockingContext.Database.AcquireDistributedLockAsync(
            $"Atomizer:{operation}",
            _options.LockTimeout,
            cancellationToken
        );
        await using var scope = await DatabaseTransactionLeasingScope.StartTransaction(_dbContext, cancellationToken);
        return await ExecuteInLeaseAsync(scope, callback, cancellationToken);
    }

    private static async Task<TResult> ExecuteInLeaseAsync<TResult>(
        DatabaseTransactionLeasingScope scope,
        Func<CancellationToken, Task<TResult>> callback,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await callback(cancellationToken);
        }
        catch
        {
            scope.Abort();
            throw;
        }
    }
}
