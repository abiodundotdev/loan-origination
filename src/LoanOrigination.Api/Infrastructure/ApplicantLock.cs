using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;

namespace LoanOrigination.Api.Infrastructure;

/// <summary>
/// Mutual exclusion per applicant while a decision is made. Without it, two applications from one person arriving
/// together could each read the same open exposure and both be approved past the exposure limit.
///
/// On PostgreSQL this is a transaction-scoped advisory lock keyed by a hash of the applicant id: it holds across
/// every replica and is released automatically when the transaction commits or rolls back. On SQLite (tests and
/// single-instance local runs) an in-process lock per applicant gives the same guarantee for one process.
/// </summary>
public sealed class ApplicantLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _local = new();

    /// <summary>Must be called inside an open transaction.</summary>
    public async Task<IAsyncDisposable> AcquireAsync(LoansDbContext db, string applicantId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({applicantId}, 0))", ct);
            return NoRelease.Instance;
        }
        var gate = _local.GetOrAdd(applicantId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; }
    }

    private sealed class NoRelease : IAsyncDisposable
    {
        public static readonly NoRelease Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
