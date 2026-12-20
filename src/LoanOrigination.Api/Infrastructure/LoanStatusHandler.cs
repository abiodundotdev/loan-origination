using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace LoanOrigination.Api.Infrastructure;

public sealed record LoanStatusChanged(Guid LoanId, Guid? ApplicationId, string Status);

/// <summary>
/// Consumes loan.status-changed from the servicing system. When a loan is settled or written off, its application's
/// offer stops counting towards the applicant's open exposure, so they can borrow again. Idempotent: closing an
/// already closed application changes nothing.
/// </summary>
public sealed class LoanStatusHandler(LoansDbContext db, TimeProvider clock, ILogger<LoanStatusHandler> log) : IMessageHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> Closing = new(StringComparer.OrdinalIgnoreCase) { "Settled", "WrittenOff" };

    public async Task HandleAsync(string topic, string key, string payload, CancellationToken ct)
    {
        var evt = JsonSerializer.Deserialize<LoanStatusChanged>(payload, Json) ?? throw new NonRetryableMessageException("Empty message");
        if (evt.ApplicationId is null || !Closing.Contains(evt.Status)) return;
        var app = await db.Applications.FirstOrDefaultAsync(a => a.Id == evt.ApplicationId, ct);
        if (app is null) { log.LogWarning("Loan {LoanId} refers to unknown application {ApplicationId}", evt.LoanId, evt.ApplicationId); return; }
        if (app.ClosedAt is not null) return;
        app.ClosedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }
}
