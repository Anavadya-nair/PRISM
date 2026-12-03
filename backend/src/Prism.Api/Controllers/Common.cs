using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Prism.Api.Data;
using Prism.Api.Services;
using Prism.Core.Adjudication;
using Prism.Core.Workflow;

namespace Prism.Api.Controllers;

public abstract class PrismController : ControllerBase
{
    protected string UserId => User.FindFirst("sub")?.Value ?? "";
    protected string UserName => User.FindFirst("name")?.Value ?? "";
    protected string? MemberId => User.FindFirst(TokenService.MemberClaim)?.Value;
    protected string PrimaryRole =>
        new[] { Roles.Admin, Roles.ClaimsOfficer, Roles.FraudAnalyst, Roles.Policyholder }.FirstOrDefault(User.IsInRole) ?? "";

    protected ObjectResult Problem400(string message) => BadRequest(new { error = message });
}

public record PageResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

// ---------------- claim submission DTO (portal + intake) ----------------
public record ClaimItemDto(string Category, string Description, decimal Quantity, decimal UnitPrice);

public record SubmitClaimDto(
    string IdempotencyKey, string? MemberId, string ProviderId, string ClaimType, DateOnly AdmissionDate, DateOnly DischargeDate,
    string PackageCode, string DiagnosisCode, string? DiagnosisDescription, bool IsAccident, string RoomCategory,
    List<ClaimItemDto> Items, List<string>? DocumentsDeclared, List<PriorConditionDto>? PriorConditions);

public record PriorConditionDto(string Code, DateOnly OnsetDate);

public class SubmitClaimValidator : AbstractValidator<SubmitClaimDto>
{
    private static readonly string[] Categories = { "ROOM_RENT", "ICU", "NURSING", "PROFESSIONAL_FEES", "OT_CHARGES", "PHARMACY", "CONSUMABLES", "IMPLANTS", "DIAGNOSTICS", "OTHER" };

    public SubmitClaimValidator(ReferenceData reference, Clock clock)
    {
        RuleFor(x => x.IdempotencyKey).NotEmpty().MaximumLength(100);
        RuleFor(x => x.ProviderId).NotEmpty();
        RuleFor(x => x.ClaimType).Must(t => t is "CASHLESS" or "REIMBURSEMENT");
        RuleFor(x => x.PackageCode).Must(p => reference.Catalog.Packages.ContainsKey(p)).WithMessage("unknown package code");
        RuleFor(x => x.DiagnosisCode).NotEmpty().MaximumLength(40);
        RuleFor(x => x.DischargeDate).GreaterThanOrEqualTo(x => x.AdmissionDate);
        RuleFor(x => x.AdmissionDate).LessThanOrEqualTo(_ => clock.Today).WithMessage("admission date cannot be in the future");
        RuleFor(x => x.RoomCategory).Must(r => r is "GENERAL" or "SEMI_PRIVATE" or "PRIVATE" or "DELUXE" or "DAYCARE");
        RuleFor(x => x.Items).NotEmpty().Must(i => i.Count <= 50);
        RuleForEach(x => x.Items).ChildRules(i =>
        {
            i.RuleFor(l => l.Category).Must(c => Categories.Contains(c)).WithMessage("unknown item category");
            i.RuleFor(l => l.Quantity).GreaterThan(0).LessThanOrEqualTo(365);
            i.RuleFor(l => l.UnitPrice).GreaterThan(0).LessThanOrEqualTo(10_000_000);
            i.RuleFor(l => l.Description).MaximumLength(200);
        });
    }
}

public static class ClaimViews
{
    public static object Summary(Claim c, string? memberName = null, double? fraudScore = null) => new
    {
        c.Id, c.ClaimNumber, c.MemberId, memberName, c.ProviderId, providerName = c.Provider?.Name, c.ClaimType, c.AdmissionDate,
        c.DischargeDate, c.SubmittedOn, c.PackageCode, c.DiagnosisDescription, c.ClaimedAmount, state = c.State.ToString(),
        c.FinalPayableAmount, fraudScore, c.Source,
    };

    /// <summary>Full claim view. includeFraud=false for policyholders (they see the decision and clauses, not fraud signals).</summary>
    public static async Task<object?> DetailAsync(PrismDbContext db, ReferenceData reference, string claimId, bool includeFraud, string? onlyMemberId = null)
    {
        var c = await db.Claims.AsNoTracking().Include(x => x.Items).Include(x => x.Provider).Include(x => x.Policy).Include(x => x.Member)
            .FirstOrDefaultAsync(x => x.Id == claimId);
        if (c is null || (onlyMemberId is not null && c.MemberId != onlyMemberId)) return null;
        var adj = await db.AdjudicationResults.AsNoTracking().Include(a => a.Trace).Where(a => a.ClaimId == claimId).OrderByDescending(a => a.Id).FirstOrDefaultAsync();
        var fraud = includeFraud ? await db.FraudScores.AsNoTracking().Where(f => f.ClaimId == claimId).OrderByDescending(f => f.Id).FirstOrDefaultAsync() : null;
        var history = await db.ClaimStateHistory.AsNoTracking().Where(h => h.ClaimId == claimId).OrderBy(h => h.Id).ToListAsync();
        var decisions = await db.ClaimDecisions.AsNoTracking().Where(d => d.ClaimId == claimId).OrderBy(d => d.Id).ToListAsync();
        var docs = await db.Documents.AsNoTracking().Where(d => d.ClaimId == claimId).OrderBy(d => d.Id).ToListAsync();
        var pkg = reference.Catalog.Packages.GetValueOrDefault(c.PackageCode);
        var required = reference.Catalog.RequiredDocuments.GetValueOrDefault(c.ClaimType) ?? Array.Empty<string>();
        var have = c.DocumentsSubmitted.Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var member = c.Member!;
        return new
        {
            claim = new
            {
                c.Id, c.ClaimNumber, c.ClaimType, c.AdmissionDate, c.DischargeDate, c.SubmittedOn, c.DiagnosisCode, c.DiagnosisDescription,
                c.PackageCode, packageDescription = pkg?.Description, c.ProcedureCode, c.IsAccident, c.RoomCategory, c.LosDays, c.ClaimedAmount,
                c.PackageBenchmark, state = c.State.ToString(), c.FinalPayableAmount, c.Source, c.ScoringAttempts, c.NextAttemptAt,
                documentsRequired = required, documentsMissing = required.Where(r => !have.Contains(r)).ToList(),
                exits = ClaimStateMachine.Exits(c.State).Select(s => s.ToString()),
            },
            // Claims staff see demographics needed to process the claim, never risk scores or clinical history.
            member = new { member.Id, name = member.FullName, member.Gender, age = AgeOn(member.BirthDate, c.AdmissionDate), member.City },
            policy = new { c.Policy!.Id, c.Policy.PolicyNumber, c.Policy.ProductCode, productName = reference.Catalog.ProductNames.GetValueOrDefault(c.Policy.ProductCode), c.Policy.SumInsured, c.Policy.InceptionDate, c.Policy.LapseDate, c.Policy.EntryAge },
            provider = c.Provider is null ? null : new { c.Provider.Id, c.Provider.Name, c.Provider.City, c.Provider.Tier, c.Provider.Specialty, c.Provider.Network },
            items = c.Items.OrderBy(i => i.LineNo).Select(i => new { i.LineNo, i.Category, i.Description, i.Quantity, i.UnitPrice, i.Amount }),
            adjudication = adj is null ? null : new
            {
                adj.RuleVersion, adj.Decision, adj.ClaimedAmount, adj.AdmissibleAmount, adj.CopayAmount, adj.PayableAmount, adj.RuleConflict,
                adj.DenialClause, adj.DenialReason, adj.CreatedAt, lines = Json.Parse(adj.LinesJson),
                trace = adj.Trace.OrderBy(t => t.Step).Select(t => new
                {
                    t.Step, t.RuleId, t.RuleName, t.ClauseId, clauseTitle = t.ClauseId is null ? null : AdjudicationEngine.ClauseTitles.GetValueOrDefault(t.ClauseId),
                    t.Outcome, t.Detail, t.AmountBefore, t.AmountAfter, inputs = Json.Parse(t.InputsJson),
                }),
            },
            fraud = fraud is null ? null : new
            {
                fraud.ModelVersion, fraud.AnomalyPercentile, fraud.RuleScore, fraud.CombinedScore, fraud.ThresholdInForce, fraud.HardRule,
                triggeredRules = Json.Parse(fraud.TriggeredRulesJson), topFeatures = Json.Parse(fraud.TopFeaturesJson),
                context = Json.Parse(fraud.ContextJson), fraud.CreatedAt,
            },
            history = history.Select(h => new { from = h.FromState?.ToString(), to = h.ToState.ToString(), h.Actor, h.Reason, h.At }),
            decisions = decisions.Select(d => new { d.Decision, d.PayableAmount, d.DecidedBy, d.Reason, d.ClauseId, clauseTitle = d.ClauseId is null ? null : AdjudicationEngine.ClauseTitles.GetValueOrDefault(d.ClauseId), d.Automated, d.OverridesEngine, d.DecidedAt }),
            documents = docs.Select(d => new { d.Id, d.DocType, d.FileName, d.SizeBytes, d.UploadedAt, d.UploadedBy }),
        };
    }

    public static int AgeOn(DateOnly birth, DateOnly on) => on.Year - birth.Year - (on < birth.AddYears(on.Year - birth.Year) ? 1 : 0);
}
