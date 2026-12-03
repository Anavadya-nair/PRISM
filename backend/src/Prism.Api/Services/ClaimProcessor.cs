using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Prism.Api.Data;
using Prism.Core.Adjudication;
using Prism.Core.Workflow;

namespace Prism.Api.Services;

public record ProcessOutcome(string ClaimId, ClaimState From, ClaimState To, string Note);

/// <summary>
/// Drives a claim through the state machine:
///   Received -> (eligibility) Ineligible | (documents) AwaitingDocuments | (rules) Adjudicated
///   Adjudicated -> (fraud score + claim-side routing) FraudReview | SeniorReview | auto-decision
/// The rule engine and router are pure (Prism.Core); this class loads inputs, persists outputs and audits.
/// State transitions, results and payout figures are written in one transaction.
/// If the ML service is unavailable the claim stays in Adjudicated and is retried with back-off:
/// nothing is auto-approved without a fraud score.
/// </summary>
public class ClaimProcessor
{
    private readonly PrismDbContext _db;
    private readonly ReferenceData _ref;
    private readonly MlClient _ml;
    private readonly AuditService _audit;
    private readonly SettingsService _settings;
    private readonly NotificationService _notify;
    private readonly Clock _clock;
    private readonly ILogger<ClaimProcessor> _log;

    public ClaimProcessor(PrismDbContext db, ReferenceData reference, MlClient ml, AuditService audit, SettingsService settings,
        NotificationService notify, Clock clock, ILogger<ClaimProcessor> log)
    {
        _db = db; _ref = reference; _ml = ml; _audit = audit; _settings = settings; _notify = notify; _clock = clock; _log = log;
    }

    public async Task<ProcessOutcome?> ProcessAsync(string claimId, CancellationToken ct = default)
    {
        var claim = await _db.Claims.Include(c => c.Items).Include(c => c.Policy).Include(c => c.Provider)
            .FirstOrDefaultAsync(c => c.Id == claimId, ct);
        if (claim is null) return null;
        var from = claim.State;
        switch (claim.State)
        {
            case ClaimState.Received:
                await IntakeAsync(claim, ct);
                if (claim.State == ClaimState.Adjudicated) await ScoreAndRouteAsync(claim, ct);
                break;
            case ClaimState.Adjudicated:
                await ScoreAndRouteAsync(claim, ct);
                break;
            case ClaimState.AwaitingDocuments:
                await CheckDocumentTimeoutAsync(claim);
                break;
        }
        return new ProcessOutcome(claim.Id, from, claim.State, "");
    }

    // ---------------- step 1: eligibility, documents, rules ----------------
    private async Task IntakeAsync(Claim claim, CancellationToken ct)
    {
        var policy = claim.Policy!;
        var snapshot = new PolicySnapshot(policy.ProductCode, policy.SumInsured, policy.InceptionDate, policy.LapseDate, policy.EntryAge);
        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        if (!AdjudicationEngine.IsPolicyActive(snapshot, claim.AdmissionDate))
        {
            var res = await AdjudicateAsync(claim, snapshot, ct);
            Move(claim, ClaimState.Ineligible, "system", res.DenialReason ?? "Policy inactive on treatment date");
            Decide(claim, res.Decision, 0m, "system:rules", res.DenialReason!, "2.1", automated: true);
            _notify.ToMember(claim.MemberId, $"Claim {claim.ClaimNumber} not admissible", "No active policy on the date of admission (clause 2.1).", $"/claims/{claim.Id}");
            await _db.SaveChangesAsync(ct);
            await _audit.AppendAsync("system", "CLAIM_INELIGIBLE", "Claim", claim.Id, new { claim.ClaimNumber, clause = "2.1" });
            await tx.CommitAsync(ct);
            return;
        }

        var required = _ref.Catalog.RequiredDocuments[claim.ClaimType];
        var have = claim.DocumentsSubmitted.Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var missing = required.Where(r => !have.Contains(r)).ToList();
        if (missing.Count > 0)
        {
            Move(claim, ClaimState.AwaitingDocuments, "system", "Missing: " + string.Join(", ", missing));
            _notify.ToMember(claim.MemberId, $"Documents needed for {claim.ClaimNumber}",
                "Please upload: " + string.Join(", ", missing.Select(m => m.Replace('_', ' ').ToLowerInvariant())), $"/claims/{claim.Id}");
            await _db.SaveChangesAsync(ct);
            await _audit.AppendAsync("system", "CLAIM_AWAITING_DOCUMENTS", "Claim", claim.Id, new { missing });
            await tx.CommitAsync(ct);
            return;
        }

        var result = await AdjudicateAsync(claim, snapshot, ct);
        Move(claim, ClaimState.Adjudicated, "system", $"Rules {result.RuleVersion}: {result.Decision}, payable {result.PayableAmount:0.00}");
        await _db.SaveChangesAsync(ct);
        await _audit.AppendAsync("system", "CLAIM_ADJUDICATED", "Claim", claim.Id,
            new { result.RuleVersion, result.Decision, result.PayableAmount, result.RuleConflict, result.DenialClause, fired = result.FiredRules });
        await tx.CommitAsync(ct);
    }

    private async Task<AdjudicationResult> AdjudicateAsync(Claim claim, PolicySnapshot snapshot, CancellationToken ct)
    {
        var declared = await _db.PedDeclarations.AsNoTracking().Where(p => p.PolicyId == claim.PolicyId).Select(p => p.Code).ToListAsync(ct);
        var input = new AdjudicationInput(snapshot, declared, claim.AdmissionDate, claim.PackageCode, claim.DiagnosisCode, claim.IsAccident,
            claim.Items.OrderBy(i => i.LineNo).Select(i => new ClaimLine(i.Category, i.Description, i.Quantity, i.UnitPrice, i.Amount)).ToList(),
            ParsePrior(claim.PriorConditions), await PaidInPolicyYearAsync(claim, ct));
        var r = new AdjudicationEngine(_ref.Catalog).Adjudicate(input);
        _db.AdjudicationResults.Add(new AdjudicationResultRow
        {
            ClaimId = claim.Id, RuleVersion = r.RuleVersion, Decision = r.Decision, ClaimedAmount = r.ClaimedAmount,
            AdmissibleAmount = r.AdmissibleAmount, CopayAmount = r.CopayAmount, PayableAmount = r.PayableAmount, RuleConflict = r.RuleConflict,
            DenialClause = r.DenialClause, DenialReason = r.DenialReason, LinesJson = Json.Of(r.Lines), CreatedAt = _clock.Now,
            Trace = r.Trace.Select(t => new RuleTraceRow
            {
                Step = t.Step, RuleId = t.RuleId, RuleName = t.RuleName, ClauseId = t.ClauseId, Outcome = t.Outcome, Detail = t.Detail,
                AmountBefore = t.AmountBefore, AmountAfter = t.AmountAfter, InputsJson = Json.Of(t.Inputs),
            }).ToList(),
        });
        return r;
    }

    public static List<PriorCondition> ParsePrior(string s) =>
        s.Split(';', StringSplitOptions.RemoveEmptyEntries)
         .Select(p => p.Split(':'))
         .Where(p => p.Length == 2 && DateOnly.TryParse(p[1], CultureInfo.InvariantCulture, out _))
         .Select(p => new PriorCondition(p[0], DateOnly.Parse(p[1], CultureInfo.InvariantCulture))).ToList();

    /// <summary>Amount already paid on this policy in the policy year containing the admission date.</summary>
    public async Task<decimal> PaidInPolicyYearAsync(Claim claim, CancellationToken ct = default)
    {
        var inception = claim.Policy!.InceptionDate;
        var years = AdjudicationEngine.MonthsBetween(inception, claim.AdmissionDate) / 12;
        var start = inception.AddYears(Math.Max(years, 0));
        var end = start.AddYears(1);
        var paid = await _db.Claims.AsNoTracking()
            .Where(c => c.PolicyId == claim.PolicyId && c.Id != claim.Id && c.FinalPayableAmount != null
                        && (c.State == ClaimState.Approved || c.State == ClaimState.PartiallyApproved)
                        && c.AdmissionDate >= start && c.AdmissionDate < end)
            .Select(c => c.FinalPayableAmount!.Value).ToListAsync(ct);
        return paid.Sum();
    }

    // ---------------- step 2: fraud score + routing ----------------
    private async Task ScoreAndRouteAsync(Claim claim, CancellationToken ct)
    {
        var adj = await _db.AdjudicationResults.AsNoTracking().Where(a => a.ClaimId == claim.Id).OrderByDescending(a => a.Id).FirstAsync(ct);
        var ctx = await BuildFraudContextAsync(claim, ct);
        FraudScoreResponse? score = null;
        try
        {
            score = await _ml.ScoreFraudAsync(ctx.Request, ct);
        }
        catch (Exception ex) when (ex is MlServiceException or HttpRequestException or TaskCanceledException)
        {
            claim.ScoringAttempts++;
            var delay = TimeSpan.FromSeconds(Math.Min(600, 10 * Math.Pow(2, Math.Min(claim.ScoringAttempts, 6))));
            claim.NextAttemptAt = _clock.Now.Add(delay);
            claim.UpdatedAt = _clock.Now;
            await _db.SaveChangesAsync(ct);
            _log.LogWarning("Fraud scoring unavailable for {Claim} (attempt {N}); retry in {Delay}: {Err}", claim.Id, claim.ScoringAttempts, delay, ex.Message);
            return;
        }

        var threshold = await _settings.GetDoubleAsync(SettingsService.FraudThreshold);
        var valueThreshold = await _settings.GetDecimalAsync(SettingsService.SeniorValueThreshold);
        var route = ClaimRouter.Route(new RoutingInput(
            PolicyActiveOnTreatmentDate: true,
            DocumentsComplete: true,
            ExactDuplicateOfPaidClaim: ctx.ExactDuplicateOfPaid,
            HardFraudRuleTriggered: score.HardRuleTriggered,
            FraudCombinedScore: score.CombinedScore,
            FraudThreshold: threshold,
            ClaimedAmount: claim.ClaimedAmount,
            SeniorReviewValueThreshold: valueThreshold,
            AdjudicationRuleConflict: adj.RuleConflict,
            AdjudicationDecision: adj.Decision));

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        _db.FraudScores.Add(new FraudScoreRow
        {
            ClaimId = claim.Id, ModelVersion = score.ModelVersion, AnomalyPercentile = score.AnomalyPercentile, RuleScore = score.RuleScore,
            CombinedScore = score.CombinedScore, ThresholdInForce = threshold, HardRule = score.HardRuleTriggered,
            TriggeredRulesJson = Json.Of(score.TriggeredRules), TopFeaturesJson = Json.Of(score.TopFeatures),
            ContextJson = Json.Of(ctx.Request.Context), CreatedAt = _clock.Now,
        });
        await RegisterModelAsync("fraud", score.ModelVersion);
        Move(claim, route.NextState, "system:router", route.Reason);
        if (route.Kind == RouteKind.AutoDecision)
        {
            Decide(claim, adj.Decision, adj.PayableAmount, "system:rules",
                adj.Decision == Decisions.Denied ? adj.DenialReason ?? "Denied by policy rule" : route.Reason,
                adj.DenialClause, automated: true);
            NotifyDecision(claim, adj.Decision, adj.PayableAmount, adj.DenialReason);
        }
        else if (route.Kind is RouteKind.FraudReview or RouteKind.SeniorReview)
        {
            _notify.ToMember(claim.MemberId, $"Claim {claim.ClaimNumber} under review",
                "Your claim is being reviewed by our team. You will be notified of the decision.", $"/claims/{claim.Id}");
        }
        await _db.SaveChangesAsync(ct);
        await _audit.AppendAsync("system:router", "CLAIM_ROUTED", "Claim", claim.Id, new
        {
            route = route.Kind.ToString(), to = route.NextState.ToString(), route.Reason, fraudModel = score.ModelVersion,
            score.CombinedScore, threshold, hard = score.HardRuleTriggered,
        });
        await tx.CommitAsync(ct);
    }

    public record FraudContext(FraudScoreRequest Request, bool ExactDuplicateOfPaid);

    /// <summary>The live equivalent of prism_ml.fraud.features.history_context: only claims submitted before this one.</summary>
    public async Task<FraudContext> BuildFraudContextAsync(Claim claim, CancellationToken ct = default)
    {
        var cat = _ref.Catalog;
        var sub = claim.SubmittedOn;
        var earlierMember = await _db.Claims.AsNoTracking()
            .Where(c => c.MemberId == claim.MemberId && c.Id != claim.Id
                        && (c.SubmittedOn < sub || (c.SubmittedOn == sub && c.Id.CompareTo(claim.Id) < 0)))
            .Select(c => new { c.Id, c.ProviderId, c.PackageCode, c.ClaimedAmount, c.AdmissionDate, c.State }).ToListAsync(ct);

        var exact = earlierMember.Count(c => c.ProviderId == claim.ProviderId && c.PackageCode == claim.PackageCode
                                               && Math.Abs(c.ClaimedAmount - claim.ClaimedAmount) < 0.5m
                                               && Math.Abs(c.AdmissionDate.DayNumber - claim.AdmissionDate.DayNumber) <= 1);
        var exactPaid = earlierMember.Any(c => (c.State == ClaimState.Approved || c.State == ClaimState.PartiallyApproved)
                                               && c.ProviderId == claim.ProviderId && c.PackageCode == claim.PackageCode
                                               && Math.Abs(c.ClaimedAmount - claim.ClaimedAmount) < 0.5m
                                               && Math.Abs(c.AdmissionDate.DayNumber - claim.AdmissionDate.DayNumber) <= 1);
        var near = earlierMember.Count(c => c.PackageCode == claim.PackageCode
                                            && Math.Abs(c.AdmissionDate.DayNumber - claim.AdmissionDate.DayNumber) <= 7
                                            && Math.Abs(c.ClaimedAmount - claim.ClaimedAmount) <= 0.10m * Math.Max(claim.ClaimedAmount, 1m)) - exact;
        var member90 = earlierMember.Count(c => claim.AdmissionDate.DayNumber - c.AdmissionDate.DayNumber is >= 0 and <= 90);

        var windowStart = sub.AddDays(-30);
        var prov = await _db.Claims.AsNoTracking()
            .Where(c => c.ProviderId == claim.ProviderId && c.Id != claim.Id && c.SubmittedOn >= windowStart
                        && (c.SubmittedOn < sub || (c.SubmittedOn == sub && c.Id.CompareTo(claim.Id) < 0)))
            .Select(c => new { c.ClaimedAmount, c.PackageCode }).ToListAsync(ct);
        var amounts = prov.Select(p => p.ClaimedAmount).Append(claim.ClaimedAmount).ToList();
        bool HighValue(string pkg) => cat.Packages.TryGetValue(pkg, out var p) && p.BaseRateInr >= 100_000m;
        var hv = prov.Count(p => HighValue(p.PackageCode)) + (HighValue(claim.PackageCode) ? 1 : 0);

        var provider = claim.Provider ?? await _db.Providers.AsNoTracking().FirstAsync(p => p.Id == claim.ProviderId, ct);
        var req = new FraudScoreRequest(
            new FraudClaim(claim.Id, claim.ClaimType, claim.AdmissionDate, claim.DischargeDate, claim.SubmittedOn, claim.PackageCode,
                claim.DiagnosisCode, claim.LosDays, claim.ClaimedAmount, claim.PackageBenchmark,
                claim.AdmissionDate.DayNumber - claim.Policy!.InceptionDate.DayNumber,
                claim.Items.Select(i => new FraudClaimItem(i.Category, i.Amount)).ToList()),
            new ClaimContext(exact, Math.Max(near, 0), member90,
                new ProviderContext(provider.Id, provider.Specialty, provider.Tier, amounts.Count,
                    Math.Round(amounts.Average(), 2), Math.Round((double)hv / amounts.Count, 4))));
        return new FraudContext(req, exactPaid);
    }

    // ---------------- human decisions ----------------
    public async Task<(bool Ok, string? Error)> HumanDecisionAsync(string claimId, string actorUserId, string actorName, string actorRole,
        string decision, decimal? payable, string reason, string? clauseId, CancellationToken ct = default)
    {
        var claim = await _db.Claims.FirstOrDefaultAsync(c => c.Id == claimId, ct);
        if (claim is null) return (false, "claim not found");
        var allowedState = actorRole switch
        {
            Roles.FraudAnalyst => ClaimState.FraudReview,
            Roles.ClaimsOfficer => ClaimState.SeniorReview,
            _ => (ClaimState?)null,
        };
        if (actorRole != Roles.Admin && claim.State != allowedState)
            return (false, $"a {actorRole} cannot decide a claim in state {claim.State}");
        if (!ClaimStateMachine.IsHumanReview(claim.State)) return (false, $"claim is not awaiting review (state {claim.State})");
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 10) return (false, "a reason of at least 10 characters is required");

        var adj = await _db.AdjudicationResults.AsNoTracking().Where(a => a.ClaimId == claimId).OrderByDescending(a => a.Id).FirstAsync(ct);
        decimal amount;
        switch (decision)
        {
            case Decisions.Denied:
                if (string.IsNullOrWhiteSpace(clauseId)) return (false, "every denial must cite a policy clause");
                amount = 0m;
                break;
            case Decisions.Approved:
                amount = adj.PayableAmount;
                if (amount <= 0) return (false, "rules give a payable of 0; approve is not possible, use partial approval with an amount or deny");
                break;
            case Decisions.PartiallyApproved:
                if (payable is null or <= 0) return (false, "partial approval needs a payable amount");
                if (payable > adj.PayableAmount) return (false, $"payable cannot exceed the rule-computed amount {adj.PayableAmount:0.00}");
                amount = payable.Value;
                break;
            default:
                return (false, "decision must be APPROVED, PARTIALLY_APPROVED or DENIED");
        }

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        Move(claim, ClaimStateMachine.FromDecision(decision), $"{actorRole}:{actorName}", reason);
        var overrides = decision != adj.Decision || amount != adj.PayableAmount;
        Decide(claim, decision, amount, $"{actorRole}:{actorName} ({actorUserId})", reason, clauseId, automated: false, overrides);
        NotifyDecision(claim, decision, amount, decision == Decisions.Denied ? $"{reason} (clause {clauseId})" : null);
        await _db.SaveChangesAsync(ct);
        await _audit.AppendAsync(actorUserId, "CLAIM_DECIDED", "Claim", claim.Id,
            new { decision, amount, reason, clauseId, role = actorRole, overridesEngine = overrides, engineDecision = adj.Decision, enginePayable = adj.PayableAmount });
        await tx.CommitAsync(ct);
        return (true, null);
    }

    public async Task<bool> DocumentsArrivedAsync(Claim claim, CancellationToken ct = default)
    {
        if (claim.State != ClaimState.AwaitingDocuments) return false;
        var required = _ref.Catalog.RequiredDocuments[claim.ClaimType];
        var have = claim.DocumentsSubmitted.Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        if (required.Any(r => !have.Contains(r))) return false;
        Move(claim, ClaimState.Received, "system", "All mandatory documents received: eligibility re-check");
        await _db.SaveChangesAsync(ct);
        await _audit.AppendAsync("system", "CLAIM_DOCUMENTS_COMPLETE", "Claim", claim.Id, new { claim.DocumentsSubmitted });
        return true;
    }

    private async Task CheckDocumentTimeoutAsync(Claim claim)
    {
        var days = int.Parse(await _settings.GetAsync(SettingsService.DocumentTimeoutDays), CultureInfo.InvariantCulture);
        if (claim.SubmittedOn.AddDays(days) >= _clock.Today) return;
        Move(claim, ClaimState.ClosedIncomplete, "system", $"Documents not received within {days} days");
        _notify.ToMember(claim.MemberId, $"Claim {claim.ClaimNumber} closed", $"Required documents were not received within {days} days. You may submit a fresh claim with all documents.", $"/claims/{claim.Id}");
        await _db.SaveChangesAsync();
        await _audit.AppendAsync("system", "CLAIM_CLOSED_INCOMPLETE", "Claim", claim.Id, new { days });
    }

    // ---------------- helpers ----------------
    private void Move(Claim claim, ClaimState to, string actor, string reason)
    {
        ClaimStateMachine.EnsureCanMove(claim.State, to);
        _db.ClaimStateHistory.Add(new ClaimStateHistory { ClaimId = claim.Id, FromState = claim.State, ToState = to, Actor = actor, Reason = reason, At = _clock.Now });
        claim.State = to;
        claim.UpdatedAt = _clock.Now;
        claim.NextAttemptAt = null;
    }

    private void Decide(Claim claim, string decision, decimal amount, string by, string reason, string? clause, bool automated, bool overrides = false)
    {
        claim.FinalPayableAmount = amount;
        _db.ClaimDecisions.Add(new ClaimDecision
        {
            ClaimId = claim.Id, Decision = decision, PayableAmount = amount, DecidedBy = by, Reason = reason, ClauseId = clause,
            Automated = automated, OverridesEngine = overrides, DecidedAt = _clock.Now,
        });
    }

    private void NotifyDecision(Claim claim, string decision, decimal amount, string? reason)
    {
        var (title, body) = decision switch
        {
            Decisions.Approved => ($"Claim {claim.ClaimNumber} approved", $"Approved for Rs {amount:N2}."),
            Decisions.PartiallyApproved => ($"Claim {claim.ClaimNumber} partially approved", $"Approved for Rs {amount:N2}. See the claim for the deductions and the clauses applied."),
            _ => ($"Claim {claim.ClaimNumber} not approved", reason ?? "See the claim for the policy clause applied."),
        };
        _notify.ToMember(claim.MemberId, title, body, $"/claims/{claim.Id}");
    }

    private async Task RegisterModelAsync(string kind, string version)
    {
        if (_db.ModelVersions.Local.Any(m => m.Version == version) || await _db.ModelVersions.AnyAsync(m => m.Version == version)) return;
        _db.ModelVersions.Add(new ModelVersionRow { Kind = kind, Version = version, FirstSeenAt = _clock.Now });
    }
}
