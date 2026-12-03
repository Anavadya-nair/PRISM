using System.Globalization;
using System.Text.Json;
using Prism.Core.Adjudication;
using Prism.Core.Policy;

namespace Prism.Tests.Core;

/// <summary>
/// Objective O3: the C# engine must match every case of the golden claim set exactly (decision, payable amount to
/// the paisa, rule conflict flag, denial clause, rule version and the set of rules that fired).
/// HAND cases were computed by hand; the rest come from the independent Python oracle.
/// </summary>
public class GoldenClaimTests
{
    private static readonly Lazy<Catalog> Cat = new(() => Catalog.Load(Path.Combine(AppContext.BaseDirectory, "Reference")));

    public static IEnumerable<object[]> Cases()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Golden", "golden_claims.json")));
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
            yield return new object[] { c.GetProperty("caseId").GetString()!, c.GetRawText() };
    }

    [Fact]
    public void GoldenSetHasAtLeast150Cases() => Assert.True(Cases().Count() >= 150);

    [Theory]
    [MemberData(nameof(Cases))]
    public void EngineMatchesGoldenCase(string caseId, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var c = doc.RootElement;
        var pol = c.GetProperty("policy");
        var clm = c.GetProperty("claim");
        var exp = c.GetProperty("expected");

        var input = new AdjudicationInput(
            new PolicySnapshot(pol.GetProperty("productCode").GetString()!, pol.GetProperty("sumInsured").GetDecimal(),
                DateOnly.Parse(pol.GetProperty("inceptionDate").GetString()!, CultureInfo.InvariantCulture),
                pol.GetProperty("lapseDate").ValueKind == JsonValueKind.Null ? null : DateOnly.Parse(pol.GetProperty("lapseDate").GetString()!, CultureInfo.InvariantCulture),
                pol.GetProperty("entryAge").GetInt32()),
            c.GetProperty("pedDeclarations").EnumerateArray().Select(p => p.GetProperty("code").GetString()!).ToList(),
            DateOnly.Parse(clm.GetProperty("admissionDate").GetString()!, CultureInfo.InvariantCulture),
            clm.GetProperty("packageCode").GetString()!,
            clm.GetProperty("diagnosisCode").GetString()!,
            clm.GetProperty("isAccident").GetBoolean(),
            clm.GetProperty("items").EnumerateArray().Select(i => new ClaimLine(
                i.GetProperty("category").GetString()!, i.GetProperty("description").GetString()!, i.GetProperty("quantity").GetDecimal(),
                i.GetProperty("unitPrice").GetDecimal(), i.GetProperty("amount").GetDecimal())).ToList(),
            clm.GetProperty("priorConditions").EnumerateArray().Select(p => new PriorCondition(
                p.GetProperty("code").GetString()!, DateOnly.Parse(p.GetProperty("onsetDate").GetString()!, CultureInfo.InvariantCulture))).ToList(),
            c.GetProperty("paidInPolicyYear").GetDecimal());

        var r = new AdjudicationEngine(Cat.Value).Adjudicate(input);

        Assert.Equal(exp.GetProperty("decision").GetString(), r.Decision);
        Assert.Equal(decimal.Parse(exp.GetProperty("payableAmount").GetString()!, CultureInfo.InvariantCulture), r.PayableAmount);
        Assert.Equal(exp.GetProperty("ruleConflict").GetBoolean(), r.RuleConflict);
        var clause = exp.GetProperty("denialClause");
        Assert.Equal(clause.ValueKind == JsonValueKind.Null ? null : clause.GetString(), r.DenialClause);
        Assert.Equal(exp.GetProperty("ruleVersion").GetString(), r.RuleVersion);
        var expectedFired = exp.GetProperty("firedRules").EnumerateArray().Select(x => x.GetString()!).OrderBy(x => x).ToList();
        Assert.Equal(expectedFired, r.FiredRules.OrderBy(x => x).ToList());
        // every adjudication emits a complete rule trace: all 12 steps, each citing a clause unless skipped
        Assert.Equal(12, r.Trace.Count);
        Assert.All(r.Trace.Where(t => t.Outcome != Outcome.Skipped), t => Assert.False(string.IsNullOrEmpty(t.ClauseId)));
        Assert.True(r.Decision != Decisions.Denied || r.DenialClause is not null, $"{caseId}: denial without clause");
    }
}
