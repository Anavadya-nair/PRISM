using Prism.Core.Adjudication;

namespace Prism.Core.Workflow;

public enum ClaimState
{
    Received,
    AwaitingDocuments,
    Ineligible,
    Adjudicated,
    FraudReview,
    SeniorReview,
    Approved,
    PartiallyApproved,
    Denied,
    ClosedIncomplete,
}

public static class ClaimStateMachine
{
    private static readonly Dictionary<ClaimState, ClaimState[]> Allowed = new()
    {
        [ClaimState.Received] = new[] { ClaimState.AwaitingDocuments, ClaimState.Ineligible, ClaimState.Adjudicated },
        [ClaimState.AwaitingDocuments] = new[] { ClaimState.Received, ClaimState.ClosedIncomplete },
        [ClaimState.Adjudicated] = new[] { ClaimState.FraudReview, ClaimState.SeniorReview, ClaimState.Approved, ClaimState.PartiallyApproved, ClaimState.Denied },
        [ClaimState.FraudReview] = new[] { ClaimState.Approved, ClaimState.PartiallyApproved, ClaimState.Denied },
        [ClaimState.SeniorReview] = new[] { ClaimState.Approved, ClaimState.PartiallyApproved, ClaimState.Denied },
        [ClaimState.Ineligible] = Array.Empty<ClaimState>(),
        [ClaimState.Approved] = Array.Empty<ClaimState>(),
        [ClaimState.PartiallyApproved] = Array.Empty<ClaimState>(),
        [ClaimState.Denied] = Array.Empty<ClaimState>(),
        [ClaimState.ClosedIncomplete] = Array.Empty<ClaimState>(),
    };

    public static bool CanMove(ClaimState from, ClaimState to) => Allowed[from].Contains(to);

    public static IReadOnlyList<ClaimState> Exits(ClaimState from) => Allowed[from];

    public static bool IsFinal(ClaimState s) => Allowed[s].Length == 0;

    public static bool IsHumanReview(ClaimState s) => s is ClaimState.FraudReview or ClaimState.SeniorReview;

    public static void EnsureCanMove(ClaimState from, ClaimState to)
    {
        if (!CanMove(from, to)) throw new InvalidOperationException($"Illegal claim transition {from} -> {to}");
    }

    public static ClaimState FromDecision(string decision) => decision switch
    {
        Decisions.Approved => ClaimState.Approved,
        Decisions.PartiallyApproved => ClaimState.PartiallyApproved,
        Decisions.Denied => ClaimState.Denied,
        Decisions.Ineligible => ClaimState.Ineligible,
        _ => throw new ArgumentOutOfRangeException(nameof(decision), decision, null),
    };
}

/// <summary>
/// Everything the router may look at. HARD WALL: this contract carries claim-side signals only.
/// There is deliberately no member health-risk, risk band, care gap or clinical field here; a unit test
/// (RoutingContractTests) fails if one is added.
/// </summary>
public sealed record RoutingInput(
    bool PolicyActiveOnTreatmentDate,
    bool DocumentsComplete,
    bool ExactDuplicateOfPaidClaim,
    bool HardFraudRuleTriggered,
    double? FraudCombinedScore,
    double FraudThreshold,
    decimal ClaimedAmount,
    decimal SeniorReviewValueThreshold,
    bool AdjudicationRuleConflict,
    string AdjudicationDecision);

public enum RouteKind { Ineligible, AwaitingDocuments, WaitForFraudScore, FraudReview, SeniorReview, AutoDecision }

public sealed record RouteDecision(RouteKind Kind, ClaimState NextState, string Reason);

public static class ClaimRouter
{
    public static RouteDecision Route(RoutingInput r)
    {
        if (!r.PolicyActiveOnTreatmentDate)
            return new(RouteKind.Ineligible, ClaimState.Ineligible, "Policy inactive on treatment date");
        if (!r.DocumentsComplete)
            return new(RouteKind.AwaitingDocuments, ClaimState.AwaitingDocuments, "Mandatory document missing");
        if (r.ExactDuplicateOfPaidClaim)
            return new(RouteKind.FraudReview, ClaimState.FraudReview, "Exact duplicate of a paid claim");
        if (r.HardFraudRuleTriggered)
            return new(RouteKind.FraudReview, ClaimState.FraudReview, "Hard fraud indicator triggered");
        if (r.FraudCombinedScore is null)
            return new(RouteKind.WaitForFraudScore, ClaimState.Adjudicated, "Fraud score unavailable: waiting (never auto-approve without a fraud score)");
        if (r.FraudCombinedScore.Value >= r.FraudThreshold)
            return new(RouteKind.FraudReview, ClaimState.FraudReview, $"Anomaly score {r.FraudCombinedScore:0.000} >= threshold {r.FraudThreshold:0.000}");
        if (r.ClaimedAmount > r.SeniorReviewValueThreshold)
            return new(RouteKind.SeniorReview, ClaimState.SeniorReview, $"Claimed amount above senior-review threshold {r.SeniorReviewValueThreshold:0}");
        if (r.AdjudicationRuleConflict)
            return new(RouteKind.SeniorReview, ClaimState.SeniorReview, "Rule conflict (possible non-disclosure inside moratorium)");
        return new(RouteKind.AutoDecision, ClaimStateMachine.FromDecision(r.AdjudicationDecision),
            r.AdjudicationDecision == Decisions.Denied
                ? "Auto-decision: denied by a documented policy rule"
                : "Auto-decision: no review signal");
    }
}
