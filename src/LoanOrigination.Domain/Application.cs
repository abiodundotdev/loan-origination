namespace LoanOrigination.Domain;

public enum DecisionOutcome { Approved, CounterOffered, Referred, Declined }

public enum RuleVerdict { Pass, Refer, Decline }

/// <summary>What the applicant asked for, plus the facts gathered about them (KYC, bureau, income).</summary>
public sealed record ApplicantProfile(
    string ApplicantId, decimal MonthlyIncome, decimal ExistingMonthlyDebt, int? BureauScore,
    bool KycVerified, int AgeYears, decimal OpenExposure);

public sealed record LoanRequest(decimal Amount, int TenorMonths, string Currency);

public sealed record RuleResult(string Rule, RuleVerdict Verdict, string Reason);

public sealed record Offer(decimal Amount, int TenorMonths, decimal AnnualRate, decimal MonthlyInstalment);

public sealed record CreditDecision(
    DecisionOutcome Outcome, Offer? Offer, IReadOnlyList<RuleResult> Rules, string PolicyVersion, DateTimeOffset DecidedAt);
