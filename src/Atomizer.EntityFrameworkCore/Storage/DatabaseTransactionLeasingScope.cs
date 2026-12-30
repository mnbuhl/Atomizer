using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Atomizer.EntityFrameworkCore.Storage;

/// <summary>
/// Wraps a database transaction as a lock mechanism for Atomizer's leasing abstraction.
/// </summary>
internal sealed class DatabaseTransactionLeasingScope : IDisposable, IAsyncDisposable
{
    private readonly IDbContextTransaction? _transaction;
    private readonly CancellationToken _cancellationToken;
    private bool _aborted;

    /// <summary>
    /// Initializes a new <see cref="DatabaseTransactionLeasingScope"/> wrapping the specified transaction.
    /// </summary>
    /// <param name="transaction">The database transaction to wrap, or <see langword="null"/> if acquisition failed.</param>
    /// <param name="cancellationToken">A token for committing the lease asynchronously.</param>
    public DatabaseTransactionLeasingScope(
        IDbContextTransaction? transaction,
        CancellationToken cancellationToken = default
    )
    {
        _transaction = transaction;
        _cancellationToken = cancellationToken;
        Acquired = transaction != null;
    }

    /// <summary>
    /// Gets a value indicating whether the transaction was successfully acquired.
    /// </summary>
    public bool Acquired { get; }

    /// <summary>
    /// Marks the scope as aborted so that <see cref="Dispose"/> and <see cref="DisposeAsync"/>
    /// roll back the transaction instead of committing it.
    /// Call this in a catch block before rethrowing when the lease body threw an exception.
    /// </summary>
    public void Abort()
    {
        _aborted = true;
    }

    /// <summary>
    /// Commits or rolls back the transaction depending on whether <see cref="Abort"/> was called.
    /// </summary>
    public void Dispose()
    {
        if (_aborted)
        {
            try
            {
                _transaction?.Rollback();
            }
            finally
            {
                _transaction?.Dispose();
            }

            return;
        }

        try
        {
            _transaction?.Commit();
        }
        catch
        {
            _transaction?.Rollback();
            throw;
        }
        finally
        {
            _transaction?.Dispose();
        }
    }

    /// <summary>
    /// Asynchronously commits or rolls back the transaction depending on whether <see cref="Abort"/> was called.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_aborted)
        {
            try
            {
                if (_transaction != null)
                {
                    await _transaction.RollbackAsync();
                }
            }
            finally
            {
                if (_transaction != null)
                {
                    await _transaction.DisposeAsync();
                }
            }

            return;
        }

        try
        {
            if (_transaction != null)
            {
                await _transaction.CommitAsync(_cancellationToken);
            }
        }
        catch
        {
            if (_transaction != null)
            {
                await _transaction.RollbackAsync();
            }
            throw;
        }
        finally
        {
            if (_transaction != null)
            {
                await _transaction.DisposeAsync();
            }
        }
    }

    internal static async Task<DatabaseTransactionLeasingScope> StartTransaction(
        DbContext dbContext,
        CancellationToken cancellationToken
    ) =>
        new(
            await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken),
            cancellationToken
        );
}
