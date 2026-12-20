using LoanOrigination.Domain;
using Microsoft.Extensions.Time.Testing;

namespace LoanOrigination.Tests;

public class DecisionEngineTests
{
    private static readonly CreditPolicy Policy = new();
    private static DecisionEngine Engine() => new(Policy,
        [new KycRule(), new AgeRule(), new LoanLimitsRule(), new BureauScoreRule(), new ExposureRule()], new FakeTimeProvider());

    private static ApplicantProfile Good(decimal income = 500_000m, decimal debt = 0m, int? score = 760, bool kyc = true, int age = 30, decimal exposure = 0m) =>
        new("app-1", income, debt, score, kyc, age, exposure);

    [Fact]
    public void Strong_applicant_is_approved_at_the_best_rate()
    {
        var d = Engine().Decide(Good(), new LoanRequest(600_000m, 12, "NGN"));
        Assert.Equal(DecisionOutcome.Approved, d.Outcome);
        Assert.Equal(0.18m, d.Offer!.AnnualRate);
        Assert.Equal(55_008.00m, d.Offer.MonthlyInstalment);
        Assert.Equal("2026.1", d.PolicyVersion);
    }

    [Fact]
    public void Every_rule_is_recorded_even_when_one_declines()
    {
        var d = Engine().Decide(Good(kyc: false, score: 400), new LoanRequest(600_000m, 12, "NGN"));
        Assert.Equal(DecisionOutcome.Declined, d.Outcome);
        Assert.Contains(d.Rules, r => r.Rule == "kyc" && r.Verdict == RuleVerdict.Decline);
        Assert.Contains(d.Rules, r => r.Rule == "bureau" && r.Verdict == RuleVerdict.Decline);
        Assert.Null(d.Offer);
    }

    [Fact]
    public void Unaffordable_request_gets_a_smaller_counter_offer_that_fits()
    {
        var applicant = Good(income: 200_000m, debt: 20_000m);
        var d = Engine().Decide(applicant, new LoanRequest(1_500_000m, 12, "NGN"));
        Assert.Equal(DecisionOutcome.CounterOffered, d.Outcome);
        Assert.True(d.Offer!.Amount < 1_500_000m);
        Assert.True((applicant.ExistingMonthlyDebt + d.Offer.MonthlyInstalment) / applicant.MonthlyIncome <= Policy.MaxDebtToIncome);
        Assert.Equal(0m, d.Offer.Amount % 1000m);
    }

    [Fact]
    public void Already_over_indebted_applicant_is_declined()
    {
        var d = Engine().Decide(Good(income: 100_000m, debt: 45_000m), new LoanRequest(100_000m, 6, "NGN"));
        Assert.Equal(DecisionOutcome.Declined, d.Outcome);
        Assert.Contains(d.Rules, r => r.Rule == "affordability" && r.Verdict == RuleVerdict.Decline);
    }

    [Theory]
    [InlineData(null)]   // thin file
    [InlineData(600)]    // referral band
    public void Borderline_bureau_results_are_referred_for_manual_review(int? score)
    {
        var d = Engine().Decide(Good(score: score), new LoanRequest(100_000m, 6, "NGN"));
        Assert.Equal(DecisionOutcome.Referred, d.Outcome);
        Assert.NotNull(d.Offer);
    }

    [Fact]
    public void Exposure_limit_and_product_limits_are_enforced()
    {
        Assert.Equal(DecisionOutcome.Declined, Engine().Decide(Good(exposure: 4_900_000m), new LoanRequest(200_000m, 6, "NGN")).Outcome);
        Assert.Equal(DecisionOutcome.Declined, Engine().Decide(Good(), new LoanRequest(5_000m, 6, "NGN")).Outcome);
        Assert.Equal(DecisionOutcome.Declined, Engine().Decide(Good(), new LoanRequest(100_000m, 36, "NGN")).Outcome);
    }

    [Fact]
    public void Max_principal_is_the_inverse_of_the_instalment_formula()
    {
        var p = Amortisation.MaxPrincipal(50_000m, 0.24m, 12);
        Assert.True(Amortisation.MonthlyInstalment(p, 0.24m, 12) <= 50_000m);
        Assert.True(Amortisation.MonthlyInstalment(p + 1000m, 0.24m, 12) > 50_000m - 1000m);
    }
}
