using Microsoft.EntityFrameworkCore;

namespace LoanOrigination.Api.Infrastructure;

public sealed class LoanApplicationRecord
{
    public Guid Id { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public string ApplicantId { get; set; } = "";
    public decimal RequestedAmount { get; set; }
    public int TenorMonths { get; set; }
    public string Currency { get; set; } = "";
    public string Outcome { get; set; } = "";
    public decimal? OfferedAmount { get; set; }
    public decimal? AnnualRate { get; set; }
    public decimal? MonthlyInstalment { get; set; }
    public string PolicyVersion { get; set; } = "";
    /// <summary>Every rule result as JSON: the audit trail a regulator or a customer complaint will ask for.</summary>
    public string RuleResultsJson { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Set when the loan is settled or written off; an open approved offer counts towards exposure until then.</summary>
    public DateTimeOffset? ClosedAt { get; set; }
}

/// <summary>
/// Transactional outbox: events are written in the same transaction as the decision, then published by a
/// background dispatcher. The decision and its event can never disagree, even if the broker is down.
/// </summary>
public sealed class OutboxMessage
{
    public long Id { get; set; }
    public Guid MessageId { get; set; }
    public string Type { get; set; } = "";
    public string Topic { get; set; } = "";
    /// <summary>Kafka key: the applicant id, so one applicant's events stay in order on one partition.</summary>
    public string Key { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? LastError { get; set; }
}

public sealed class LoansDbContext(DbContextOptions<LoansDbContext> options) : DbContext(options)
{
    public DbSet<LoanApplicationRecord> Applications => Set<LoanApplicationRecord>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<LoanApplicationRecord>(e =>
        {
            e.ToTable("loan_applications");
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.HasIndex(x => x.ApplicantId);
            foreach (var p in new[] { nameof(LoanApplicationRecord.RequestedAmount), nameof(LoanApplicationRecord.OfferedAmount), nameof(LoanApplicationRecord.MonthlyInstalment) })
                e.Property(p).HasPrecision(18, 2);
            e.Property(x => x.AnnualRate).HasPrecision(6, 4);
        });
        b.Entity<OutboxMessage>(e =>
        {
            e.ToTable("outbox_messages");
            e.HasIndex(x => x.DispatchedAt);
            e.HasIndex(x => x.MessageId).IsUnique();
        });
    }
}
