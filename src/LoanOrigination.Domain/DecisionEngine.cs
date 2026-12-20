namespace LoanOrigination.Domain;

public interface IDecisionRule
{
    RuleResult Evaluate(ApplicantProfile applicant, LoanRequest request, CreditPolicy policy);
}

public sealed class KycRule : IDecisionRule
{
    public RuleResult Evaluate(ApplicantProfile a, LoanRequest r, CreditPolicy p) =>
        a.KycVerified ? new("kyc", RuleVerdict.Pass, "Identity verified")
                      : new("kyc", RuleVerdict.Decline, "Identity not verified");
}

public sealed class AgeRule : IDecisionRule
{
    public RuleResult Evaluate(ApplicantProfile a, LoanRequest r, CreditPolicy p) =>
        a.AgeYears >= p.MinimumAge ? new("age", RuleVerdict.Pass, $"Age {a.AgeYears}")
                                   : new("age", RuleVerdict.Decline, $"Below minimum age {p.MinimumAge}");
}

public sealed class LoanLimitsRule : IDecisionRule
{
    public RuleResult Evaluate(ApplicantProfile a, LoanRequest r, CreditPolicy p)
    {
        if (r.Amount < p.MinimumLoan || r.Amount > p.MaximumLoan) return new("limits", RuleVerdict.Decline, "Amount outside product limits");
        if (r.TenorMonths is < 1 || r.TenorMonths > p.MaxTenorMonths) return new("limits", RuleVerdict.Decline, "Tenor outside product limits");
        return new("limits", RuleVerdict.Pass, "Within product limits");
    }
}

public sealed class BureauScoreRule : IDecisionRule
{
    public RuleResult Evaluate(ApplicantProfile a, LoanRequest r, CreditPolicy p) => a.BureauScore switch
    {
        null => new("bureau", RuleVerdict.Refer, "No bureau record (thin file): manual review"),
        var s when s < p.MinimumBureauScore => new("bureau", RuleVerdict.Decline, $"Score {s} below {p.MinimumBureauScore}"),
        var s when s < p.ReferBelowScore => new("bureau", RuleVerdict.Refer, $"Score {s} in the referral band"),
        var s => new("bureau", RuleVerdict.Pass, $"Score {s}"),
    };
}

public sealed class ExposureRule : IDecisionRule
{
    public RuleResult Evaluate(ApplicantProfile a, LoanRequest r, CreditPolicy p) =>
        a.OpenExposure + r.Amount <= p.MaxTotalExposure
            ? new("exposure", RuleVerdict.Pass, "Total exposure within limit")
            : new("exposure", RuleVerdict.Decline, "Total exposure above limit");
}

/// <summary>
/// Runs every rule (so the audit trail shows all reasons, not just the first failure), then prices the loan and
/// checks affordability. If the requested amount breaks the debt-to-income limit but a smaller loan fits, it counter-offers.
/// </summary>
public sealed class DecisionEngine(CreditPolicy policy, IEnumerable<IDecisionRule> rules, TimeProvider clock)
{
    public CreditDecision Decide(ApplicantProfile applicant, LoanRequest request)
    {
        var results = rules.Select(r => r.Evaluate(applicant, request, policy)).ToList();
        var now = clock.GetUtcNow();

        if (results.Any(r => r.Verdict == RuleVerdict.Decline))
            return new(DecisionOutcome.Declined, null, results, policy.Version, now);

        var rate = policy.RateFor(applicant.BureauScore ?? 0);
        var instalment = Amortisation.MonthlyInstalment(request.Amount, rate, request.TenorMonths);
        var budget = applicant.MonthlyIncome * policy.MaxDebtToIncome - applicant.ExistingMonthlyDebt;
        var dti = applicant.MonthlyIncome == 0 ? 1m : (applicant.ExistingMonthlyDebt + instalment) / applicant.MonthlyIncome;

        if (dti <= policy.MaxDebtToIncome)
        {
            results.Add(new("affordability", RuleVerdict.Pass, $"Debt-to-income {dti:P1}"));
            var outcome = results.Any(r => r.Verdict == RuleVerdict.Refer) ? DecisionOutcome.Referred : DecisionOutcome.Approved;
            return new(outcome, new Offer(request.Amount, request.TenorMonths, rate, instalment), results, policy.Version, now);
        }

        var maxPrincipal = budget > 0 ? Amortisation.MaxPrincipal(budget, rate, request.TenorMonths) : 0m;
        if (maxPrincipal >= policy.MinimumLoan && !results.Any(r => r.Verdict == RuleVerdict.Refer))
        {
            results.Add(new("affordability", RuleVerdict.Refer, $"Debt-to-income {dti:P1}; counter-offer {maxPrincipal:N0}"));
            var counter = new Offer(maxPrincipal, request.TenorMonths, rate, Amortisation.MonthlyInstalment(maxPrincipal, rate, request.TenorMonths));
            return new(DecisionOutcome.CounterOffered, counter, results, policy.Version, now);
        }

        results.Add(new("affordability", RuleVerdict.Decline, $"Debt-to-income {dti:P1} above {policy.MaxDebtToIncome:P0}"));
        return new(DecisionOutcome.Declined, null, results, policy.Version, now);
    }
}
