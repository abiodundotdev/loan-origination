using System.Text.Json;
using LoanOrigination.Api.Infrastructure;
using LoanOrigination.Domain;
using Microsoft.EntityFrameworkCore;

namespace LoanOrigination.Api.Endpoints;

public sealed record ApplicationRequest(ApplicantProfile Applicant, LoanRequest Loan);
public sealed record ApplicationResponse(Guid Id, string Outcome, Offer? Offer, IReadOnlyList<RuleResult> Rules, string PolicyVersion, DateTimeOffset DecidedAt);
public sealed record LoanDecisionEvent(Guid ApplicationId, string ApplicantId, string Outcome, Offer? Offer, string PolicyVersion, DateTimeOffset DecidedAt);

public static class ApplicationEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapApplicationEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/applications").WithTags("Applications");

        // Idempotency-Key lets a mobile client retry on a flaky network without creating a second application.
        g.MapPost("/", async (ApplicationRequest req, HttpRequest http, LoansDbContext db, DecisionEngine engine, ApplicantLock locks,
            LoanMetrics metrics, IConfiguration config, CancellationToken ct) =>
        {
            var key = http.Headers["Idempotency-Key"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(key)) return Results.Problem("Idempotency-Key header is required.", statusCode: 400);

            var existing = await db.Applications.AsNoTracking().FirstOrDefaultAsync(a => a.IdempotencyKey == key, ct);
            if (existing is not null) return Results.Ok(ToResponse(existing));

            // One decision per applicant at a time (see ApplicantLock), inside one transaction with the insert.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await using var held = await locks.AcquireAsync(db, req.Applicant.ApplicantId, ct);
            existing = await db.Applications.AsNoTracking().FirstOrDefaultAsync(a => a.IdempotencyKey == key, ct);
            if (existing is not null) return Results.Ok(ToResponse(existing));

            // Exposure = what other lenders report + this lender's own open offers, read under the lock.
            var ours = await db.Applications.Where(a => a.ApplicantId == req.Applicant.ApplicantId && a.ClosedAt == null && a.OfferedAmount != null)
                .Select(a => a.OfferedAmount!.Value).ToListAsync(ct);
            var applicant = req.Applicant with { OpenExposure = req.Applicant.OpenExposure + ours.Sum() };
            var decision = engine.Decide(applicant, req.Loan);
            var record = new LoanApplicationRecord
            {
                Id = Guid.NewGuid(), IdempotencyKey = key, ApplicantId = req.Applicant.ApplicantId,
                RequestedAmount = req.Loan.Amount, TenorMonths = req.Loan.TenorMonths, Currency = req.Loan.Currency.ToUpperInvariant(),
                Outcome = decision.Outcome.ToString(), OfferedAmount = decision.Offer?.Amount, AnnualRate = decision.Offer?.AnnualRate,
                MonthlyInstalment = decision.Offer?.MonthlyInstalment, PolicyVersion = decision.PolicyVersion,
                RuleResultsJson = JsonSerializer.Serialize(decision.Rules, Json), CreatedAt = decision.DecidedAt,
            };
            var evt = new LoanDecisionEvent(record.Id, record.ApplicantId, record.Outcome, decision.Offer, decision.PolicyVersion, decision.DecidedAt);

            // Decision and outbox row commit together, or not at all.
            db.Applications.Add(record);
            db.Outbox.Add(new OutboxMessage
            {
                MessageId = Guid.NewGuid(), Type = $"loan.{decision.Outcome.ToString().ToLowerInvariant()}",
                Topic = config["Kafka:Topics:Decisions"] ?? "loan.decisions", Key = record.ApplicantId,
                Payload = JsonSerializer.Serialize(evt, Json), CreatedAt = decision.DecidedAt,
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            metrics.Decided(record.Outcome);
            return Results.Created($"/applications/{record.Id}", ToResponse(record));
        });

        g.MapGet("/{id:guid}", async (Guid id, LoansDbContext db, CancellationToken ct) =>
            await db.Applications.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct) is { } r ? Results.Ok(ToResponse(r)) : Results.NotFound());
    }

    private static ApplicationResponse ToResponse(LoanApplicationRecord r) => new(
        r.Id, r.Outcome,
        r.OfferedAmount is null ? null : new Offer(r.OfferedAmount.Value, r.TenorMonths, r.AnnualRate!.Value, r.MonthlyInstalment!.Value),
        JsonSerializer.Deserialize<List<RuleResult>>(r.RuleResultsJson, Json)!, r.PolicyVersion, r.CreatedAt);
}
