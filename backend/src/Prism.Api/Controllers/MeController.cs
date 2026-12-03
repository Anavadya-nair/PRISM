using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Prism.Api.Data;
using Prism.Api.Services;
using Prism.Core.Adjudication;
using Prism.Core.Workflow;

namespace Prism.Api.Controllers;

/// <summary>Policyholder portal. Row-level security: every query is filtered by the member id in the caller's token.</summary>
[ApiController]
[Route("api/me")]
[Authorize(Roles = Roles.Policyholder)]
public class MeController : PrismController
{
    private readonly PrismDbContext _db;
    private readonly ReferenceData _ref;
    private readonly ClaimIntake _intake;
    private readonly AuditService _audit;
    private readonly Clock _clock;

    public MeController(PrismDbContext db, ReferenceData reference, ClaimIntake intake, AuditService audit, Clock clock)
    {
        _db = db; _ref = reference; _intake = intake; _audit = audit; _clock = clock;
    }

    private string Mid => MemberId ?? throw new UnauthorizedAccessException("policyholder account without member link");

    [HttpGet("summary")]
    public async Task<IActionResult> Summary()
    {
        var m = await _db.Members.AsNoTracking().FirstAsync(x => x.Id == Mid);
        var p = await _db.Policies.AsNoTracking().Where(x => x.MemberId == Mid).OrderByDescending(x => x.InceptionDate).FirstAsync();
        var years = Math.Max(AdjudicationEngine.MonthsBetween(p.InceptionDate, _clock.Today) / 12, 0);
        var yearStart = p.InceptionDate.AddYears(years);
        var used = (await _db.Claims.AsNoTracking()
            .Where(c => c.PolicyId == p.Id && c.FinalPayableAmount != null && c.AdmissionDate >= yearStart
                        && (c.State == ClaimState.Approved || c.State == ClaimState.PartiallyApproved))
            .Select(c => c.FinalPayableAmount!.Value).ToListAsync()).Sum();
        var peds = await _db.PedDeclarations.AsNoTracking().Where(x => x.PolicyId == p.Id).Select(x => new { x.Code, x.Description, x.OnsetDate }).ToListAsync();
        var version = _ref.Catalog.VersionFor(p.ProductCode, _clock.Today);
        return Ok(new
        {
            member = new { m.Id, name = m.FullName, m.Gender, m.BirthDate, m.City, m.State },
            policy = new
            {
                p.Id, p.PolicyNumber, p.ProductCode, productName = _ref.Catalog.ProductNames.GetValueOrDefault(p.ProductCode), p.SumInsured,
                p.InceptionDate, p.LapseDate, active = AdjudicationEngine.IsPolicyActive(new PolicySnapshot(p.ProductCode, p.SumInsured, p.InceptionDate, p.LapseDate, p.EntryAge), _clock.Today),
                policyYearStart = yearStart, usedThisYear = used, balance = Math.Max(p.SumInsured - used, 0),
                ruleVersion = version.Version,
                keyTerms = version.Rules.Select(r => new { r.Key, r.Value, r.Clause, clauseTitle = AdjudicationEngine.ClauseTitles.GetValueOrDefault(r.Clause) }),
                declaredConditions = peds,
            },
            claims = new
            {
                total = await _db.Claims.CountAsync(c => c.MemberId == Mid),
                open = await _db.Claims.CountAsync(c => c.MemberId == Mid && c.State != ClaimState.Approved && c.State != ClaimState.PartiallyApproved
                                                        && c.State != ClaimState.Denied && c.State != ClaimState.Ineligible && c.State != ClaimState.ClosedIncomplete),
            },
            unreadNotifications = await _db.Notifications.CountAsync(n => n.MemberId == Mid && n.ReadAt == null),
        });
    }

    [HttpGet("claims")]
    public async Task<IActionResult> Claims()
    {
        var list = await _db.Claims.AsNoTracking().Include(c => c.Provider).Where(c => c.MemberId == Mid)
            .OrderByDescending(c => c.SubmittedOn).ThenByDescending(c => c.CreatedAt).ToListAsync();
        return Ok(list.Select(c => ClaimViews.Summary(c)));
    }

    [HttpGet("claims/{id}")]
    public async Task<IActionResult> Claim(string id)
    {
        var detail = await ClaimViews.DetailAsync(_db, _ref, id, includeFraud: false, onlyMemberId: Mid);
        return detail is null ? NotFound() : Ok(detail);
    }

    [HttpPost("claims")]
    public async Task<IActionResult> Submit(SubmitClaimDto dto, [FromServices] IValidator<SubmitClaimDto> validator)
    {
        var v = await validator.ValidateAsync(dto);
        if (!v.IsValid) return BadRequest(new { error = "validation failed", details = v.Errors.Select(e => new { e.PropertyName, e.ErrorMessage }) });
        if (dto.ClaimType != "REIMBURSEMENT") return Problem400("policyholders submit reimbursement claims; cashless claims come from the hospital");
        var (claim, created, error) = await _intake.CreateAsync(dto with { DocumentsDeclared = new() }, Mid, "PORTAL", UserId);
        if (error is not null) return Problem400(error);
        return created ? CreatedAtAction(nameof(Claim), new { id = claim!.Id }, new { claim!.Id, claim.ClaimNumber })
                       : Ok(new { claim!.Id, claim.ClaimNumber, idempotentReplay = true });
    }

    [HttpPost("claims/{id}/documents")]
    [RequestSizeLimit(11 * 1024 * 1024)]
    public async Task<IActionResult> Upload(string id, [FromForm] string docType, IFormFile file)
    {
        var claim = await _db.Claims.FirstOrDefaultAsync(c => c.Id == id && c.MemberId == Mid);
        if (claim is null) return NotFound();
        if (ClaimStateMachine.IsFinal(claim.State)) return Problem400("claim is closed");
        var (ok, error) = await _intake.UploadDocumentAsync(claim, docType, file, UserId);
        return ok ? Ok(new { claim.DocumentsSubmitted }) : Problem400(error!);
    }

    [HttpGet("notifications")]
    public async Task<IActionResult> Notifications() =>
        Ok(await _db.Notifications.AsNoTracking().Where(n => n.MemberId == Mid).OrderByDescending(n => n.CreatedAt).Take(100).ToListAsync());

    [HttpPost("notifications/{id:long}/read")]
    public async Task<IActionResult> Read(long id)
    {
        var n = await _db.Notifications.FirstOrDefaultAsync(x => x.Id == id && x.MemberId == Mid);
        if (n is null) return NotFound();
        n.ReadAt ??= _clock.Now;
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpGet("consents")]
    public async Task<IActionResult> Consents() =>
        Ok(await _db.Consents.AsNoTracking().Where(c => c.MemberId == Mid).OrderBy(c => c.Purpose).ThenByDescending(c => c.RecordedAt).ToListAsync());

    public record ConsentDto(bool Granted);

    [HttpPut("consents/{purpose}")]
    public async Task<IActionResult> SetConsent(string purpose, ConsentDto dto)
    {
        if (purpose != MemberPipeline.OutreachPurpose) return Problem400("only PREVENTIVE_OUTREACH consent can be changed here; claims processing consent is part of the policy contract");
        var c = await _db.Consents.FirstOrDefaultAsync(x => x.MemberId == Mid && x.Purpose == purpose);
        if (c is null) _db.Consents.Add(c = new Consent { MemberId = Mid, Purpose = purpose });
        c.Granted = dto.Granted;
        c.RecordedAt = _clock.Now;
        c.Source = "member portal";
        if (!dto.Granted)
        {
            // Withdrawal takes effect immediately: drop any outreach not yet reviewed.
            var pending = await _db.OutreachTasks.Where(t => t.MemberId == Mid && t.Status == "PENDING_REVIEW").ToListAsync();
            _db.OutreachTasks.RemoveRange(pending);
        }
        await _db.SaveChangesAsync();
        await _audit.AppendAsync(UserId, "CONSENT_CHANGED", "Member", Mid, new { purpose, dto.Granted });
        return NoContent();
    }

    /// <summary>Preventive-care reminders that a reviewer approved. The member never sees raw risk scores.</summary>
    [HttpGet("reminders")]
    public async Task<IActionResult> Reminders()
    {
        var tasks = await _db.OutreachTasks.AsNoTracking().Where(t => t.MemberId == Mid && t.Status == "APPROVED").OrderByDescending(t => t.ReviewedAt).ToListAsync();
        return Ok(tasks.Select(t => new { t.Id, t.ReviewedAt, items = Json.Parse(t.ReasonsJson) }));
    }
}

[ApiController]
[Route("api/reference")]
[Authorize]
public class ReferenceController : PrismController
{
    private readonly PrismDbContext _db;
    private readonly ReferenceData _ref;
    public ReferenceController(PrismDbContext db, ReferenceData reference) { _db = db; _ref = reference; }

    [HttpGet("claim-form")]
    public async Task<IActionResult> ClaimForm()
    {
        var providers = await _db.Providers.AsNoTracking().OrderBy(p => p.City).ThenBy(p => p.Name)
            .Select(p => new { p.Id, p.Name, p.City, p.Network, p.Specialty }).ToListAsync();
        return Ok(new
        {
            providers,
            packages = _ref.Catalog.Packages.Values.OrderBy(p => p.Specialty).Select(p => new { p.Code, p.Description, p.Specialty, p.Kind, p.AllowedDiagnoses, p.IsAccident }),
            requiredDocuments = _ref.Catalog.RequiredDocuments,
            itemCategories = new[] { "ROOM_RENT", "ICU", "NURSING", "PROFESSIONAL_FEES", "OT_CHARGES", "PHARMACY", "CONSUMABLES", "IMPLANTS", "DIAGNOSTICS", "OTHER" },
            roomCategories = new[] { "GENERAL", "SEMI_PRIVATE", "PRIVATE", "DELUXE", "DAYCARE" },
            clauses = AdjudicationEngine.ClauseTitles,
        });
    }
}
