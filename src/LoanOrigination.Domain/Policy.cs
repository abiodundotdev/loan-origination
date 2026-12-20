namespace LoanOrigination.Domain;

/// <summary>Lending policy limits. Versioned, so every decision records which policy produced it.</summary>
public sealed record CreditPolicy
{
    public string Version { get; init; } = "2026.1";
    public int MinimumAge { get; init; } = 18;
    public int MinimumBureauScore { get; init; } = 550;
    public int ReferBelowScore { get; init; } = 620;
    public decimal MaxDebtToIncome { get; init; } = 0.40m;
    public decimal MaxTotalExposure { get; init; } = 5_000_000m;
    public decimal MinimumLoan { get; init; } = 10_000m;
    public decimal MaximumLoan { get; init; } = 2_000_000m;
    public int MaxTenorMonths { get; init; } = 24;

    /// <summary>Risk-based pricing: a better bureau score earns a lower annual rate.</summary>
    public decimal RateFor(int score) => score switch
    {
        >= 750 => 0.18m,
        >= 680 => 0.24m,
        >= 620 => 0.30m,
        _ => 0.36m,
    };
}

public static class Amortisation
{
    /// <summary>Level monthly instalment on a reducing balance: P * r / (1 - (1 + r)^-n).</summary>
    public static decimal MonthlyInstalment(decimal principal, decimal annualRate, int months)
    {
        if (annualRate == 0) return decimal.Round(principal / months, 2, MidpointRounding.AwayFromZero);
        var r = (double)annualRate / 12d;
        var factor = r / (1 - Math.Pow(1 + r, -months));
        return decimal.Round(principal * (decimal)factor, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>Largest principal whose instalment fits within a monthly budget (inverse of the formula above).</summary>
    public static decimal MaxPrincipal(decimal monthlyBudget, decimal annualRate, int months)
    {
        var r = (double)annualRate / 12d;
        var pv = r == 0 ? (double)monthlyBudget * months : (double)monthlyBudget * (1 - Math.Pow(1 + r, -months)) / r;
        return decimal.Floor((decimal)pv / 1000m) * 1000m; // offers are made in round thousands
    }
}
