using System.Diagnostics.Metrics;

namespace LoanOrigination.Api.Infrastructure;

public sealed class LoanMetrics(IMeterFactory factory)
{
    public const string MeterName = "LoanOrigination";
    private readonly Counter<long> _decisions = factory.Create(MeterName).CreateCounter<long>("loans.decisions");

    /// <summary>Approval, counter-offer, referral and decline rates per outcome, for the risk dashboard.</summary>
    public void Decided(string outcome) => _decisions.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}
