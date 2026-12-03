using Prism.Core.Adjudication;
using Prism.Core.Audit;
using Prism.Core.CareGaps;
using Prism.Core.Workflow;

namespace Prism.Tests.Core;

public class RoutingContractTests
{
    /// <summary>Objective O5 / hard wall: no patient-risk field may exist in the routing input contract.</summary>
    [Fact]
    public void RoutingInputHasNoMemberRiskField()
    {
        var forbidden = new[] { "risk", "health", "band", "caregap", "gap", "clinical", "condition", "hba1c", "chronic", "probability" };
        var props = typeof(RoutingInput).GetProperties().Select(p => p.Name.ToLowerInvariant()).ToList();
        Assert.NotEmpty(props);
        foreach (var p in props)
            Assert.DoesNotContain(forbidden, f => p.Contains(f));
    }

    private static RoutingInput Base() => new(true, true, false, false, 0.1, 0.86, 50_000m, 200_000m, false, Decisions.Approved);

    public static IEnumerable<object[]> Routes() => new[]
    {
        new object[] { Base() with { PolicyActiveOnTreatmentDate = false }, RouteKind.Ineligible, ClaimState.Ineligible },
        new object[] { Base() with { DocumentsComplete = false }, RouteKind.AwaitingDocuments, ClaimState.AwaitingDocuments },
        new object[] { Base() with { ExactDuplicateOfPaidClaim = true }, RouteKind.FraudReview, ClaimState.FraudReview },
        new object[] { Base() with { HardFraudRuleTriggered = true }, RouteKind.FraudReview, ClaimState.FraudReview },
        new object[] { Base() with { FraudCombinedScore = null }, RouteKind.WaitForFraudScore, ClaimState.Adjudicated },
        new object[] { Base() with { FraudCombinedScore = 0.9 }, RouteKind.FraudReview, ClaimState.FraudReview },
        new object[] { Base() with { ClaimedAmount = 250_000m }, RouteKind.SeniorReview, ClaimState.SeniorReview },
        new object[] { Base() with { AdjudicationRuleConflict = true }, RouteKind.SeniorReview, ClaimState.SeniorReview },
        new object[] { Base(), RouteKind.AutoDecision, ClaimState.Approved },
        new object[] { Base() with { AdjudicationDecision = Decisions.PartiallyApproved }, RouteKind.AutoDecision, ClaimState.PartiallyApproved },
        new object[] { Base() with { AdjudicationDecision = Decisions.Denied }, RouteKind.AutoDecision, ClaimState.Denied },
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public void EveryRouteIsReachable(RoutingInput input, RouteKind kind, ClaimState next)
    {
        var d = ClaimRouter.Route(input);
        Assert.Equal(kind, d.Kind);
        Assert.Equal(next, d.NextState);
    }

    [Fact]
    public void AnomalyScoreAloneNeverDenies()
    {
        // Highest possible anomaly score on an otherwise payable claim goes to a human, never to Denied.
        var d = ClaimRouter.Route(Base() with { FraudCombinedScore = 1.0, HardFraudRuleTriggered = true, ExactDuplicateOfPaidClaim = true });
        Assert.Equal(ClaimState.FraudReview, d.NextState);
    }
}

public class StateMachineTests
{
    [Theory]
    [InlineData(ClaimState.Received, ClaimState.Adjudicated, true)]
    [InlineData(ClaimState.Received, ClaimState.Approved, false)]
    [InlineData(ClaimState.AwaitingDocuments, ClaimState.Received, true)]
    [InlineData(ClaimState.AwaitingDocuments, ClaimState.ClosedIncomplete, true)]
    [InlineData(ClaimState.FraudReview, ClaimState.Denied, true)]
    [InlineData(ClaimState.Approved, ClaimState.Denied, false)]
    [InlineData(ClaimState.Denied, ClaimState.Approved, false)]
    [InlineData(ClaimState.Adjudicated, ClaimState.Received, false)]
    public void Transitions(ClaimState from, ClaimState to, bool allowed) => Assert.Equal(allowed, ClaimStateMachine.CanMove(from, to));

    [Fact]
    public void IllegalTransitionThrows() =>
        Assert.Throws<InvalidOperationException>(() => ClaimStateMachine.EnsureCanMove(ClaimState.Ineligible, ClaimState.Approved));

    [Fact]
    public void EveryNonFinalStateHasAnExit()
    {
        foreach (var s in Enum.GetValues<ClaimState>().Where(s => !ClaimStateMachine.IsFinal(s)))
            Assert.NotEmpty(ClaimStateMachine.Exits(s));
    }
}

public class CareGapTests
{
    private static CareGapEngine Engine() =>
        new(CareGapRuleSet.Load(Path.Combine(AppContext.BaseDirectory, "Reference", "care_gap_rules.json")));

    [Fact]
    public void MonitoredDiabeticHasNoHba1cGap()
    {
        var gaps = Engine().Evaluate(new[] { new MemberCondition("44054006", new DateOnly(2015, 1, 1)) },
            new[] { new MemberObservation("4548-4", new DateOnly(2026, 9, 1)), new MemberObservation("33914-3", new DateOnly(2026, 2, 1)) },
            new DateOnly(2026, 11, 30));
        Assert.Empty(gaps);
    }

    [Fact]
    public void OverdueDiabeticHasHba1cAndKidneyGaps()
    {
        var gaps = Engine().Evaluate(new[] { new MemberCondition("44054006", new DateOnly(2015, 1, 1)) },
            new[] { new MemberObservation("4548-4", new DateOnly(2025, 12, 1)) }, new DateOnly(2026, 11, 30));
        Assert.Contains(gaps, g => g.RuleId == "CG-DM-HBA1C" && g.LastTestDate == new DateOnly(2025, 12, 1));
        Assert.Contains(gaps, g => g.RuleId == "CG-DM-KIDNEY" && g.LastTestDate is null);
    }

    [Fact]
    public void ConditionAfterAsOfDateIsIgnored()
    {
        var gaps = Engine().Evaluate(new[] { new MemberCondition("38341003", new DateOnly(2027, 1, 1)) },
            Array.Empty<MemberObservation>(), new DateOnly(2026, 11, 30));
        Assert.Empty(gaps);
    }

    [Fact]
    public void PriorityIsGapsTimesRisk() => Assert.Equal(0.9, CareGapEngine.Priority(2, 0.45));
}

public class HashChainTests
{
    private static List<AuditRecord> Chain(int n)
    {
        var list = new List<AuditRecord>();
        var prev = HashChain.Genesis;
        for (var i = 1; i <= n; i++)
        {
            var at = new DateTimeOffset(2026, 12, 1, 10, 0, i, TimeSpan.Zero);
            var h = HashChain.Compute(i, at, "user", "ACTION", "Claim", $"C{i}", "{\"x\":" + i + "}", prev);
            list.Add(new AuditRecord(i, at, "user", "ACTION", "Claim", $"C{i}", "{\"x\":" + i + "}", prev, h));
            prev = h;
        }
        return list;
    }

    [Fact]
    public void IntactChainVerifies() => Assert.True(HashChain.Verify(Chain(10)).Valid);

    [Fact]
    public void EditedRowIsDetected()
    {
        var c = Chain(10);
        c[4] = c[4] with { Payload = "{\"x\":999}" };
        var v = HashChain.Verify(c);
        Assert.False(v.Valid);
        Assert.Equal(5, v.FirstBrokenSeq);
    }

    [Fact]
    public void DeletedRowIsDetected()
    {
        var c = Chain(10);
        c.RemoveAt(3);
        Assert.False(HashChain.Verify(c).Valid);
    }
}
