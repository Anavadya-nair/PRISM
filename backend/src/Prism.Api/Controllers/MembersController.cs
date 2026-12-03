using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Prism.Api.Data;
using Prism.Api.Services;
using Prism.Core.Adjudication;

namespace Prism.Api.Controllers;

/// <summary>
/// Member lookup. Data minimisation by role: claims officers see demographics, policy and claims; only Admin
/// (standing in for a care-management reviewer) sees risk scores, care gaps and clinical history.
/// </summary>
[ApiController]
[Route("api/members")]
[Authorize(Roles = $"{Roles.ClaimsOfficer},{Roles.Admin}")]
public class MembersController : PrismController
{
    private readonly PrismDbContext _db;
    private readonly ReferenceData _ref;
    private readonly MemberPipeline _pipeline;
    private readonly Clock _clock;

    public MembersController(PrismDbContext db, ReferenceData reference, MemberPipeline pipeline, Clock clock)
    {
        _db = db; _ref = reference; _pipeline = pipeline; _clock = clock;
    }

    [HttpGet]
    public async Task<IActionResult> List(string? search, int page = 1, int pageSize = 25)
    {
        pageSize = Math.Clamp(pageSize, 1, 100);
        var q = _db.Members.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var t = search.Trim();
            q = q.Where(m => m.FirstName.Contains(t) || m.LastName.Contains(t) || m.Id.Contains(t) || m.City.Contains(t));
        }
        var total = await q.CountAsync();
        var rows = await q.OrderBy(m => m.LastName).ThenBy(m => m.FirstName).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        var ids = rows.Select(r => r.Id).ToList();
        var pols = await _db.Policies.AsNoTracking().Where(p => ids.Contains(p.MemberId)).ToListAsync();
        var risk = User.IsInRole(Roles.Admin) ? await _pipeline.LatestRiskAsync(ids) : new Dictionary<string, RiskAssessment>();
        return Ok(new PageResult<object>(rows.Select(m =>
        {
            var p = pols.FirstOrDefault(x => x.MemberId == m.Id);
            return (object)new
            {
                m.Id, name = m.FullName, m.Gender, age = ClaimViews.AgeOn(m.BirthDate, _clock.Today), m.City,
                policy = p is null ? null : new { p.PolicyNumber, p.ProductCode, p.SumInsured },
                riskBand = risk.TryGetValue(m.Id, out var r) ? r.Band : null,
            };
        }).ToList(), total, page, pageSize));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id)
    {
        var m = await _db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (m is null) return NotFound();
        var p = await _db.Policies.AsNoTracking().Where(x => x.MemberId == id).ToListAsync();
        var claims = await _db.Claims.AsNoTracking().Include(c => c.Provider).Where(c => c.MemberId == id).OrderByDescending(c => c.SubmittedOn).ToListAsync();
        var basic = new
        {
            member = new { m.Id, name = m.FullName, m.Gender, m.BirthDate, age = ClaimViews.AgeOn(m.BirthDate, _clock.Today), m.City, m.State, m.Tier },
            policies = p.Select(x => new { x.Id, x.PolicyNumber, x.ProductCode, productName = _ref.Catalog.ProductNames.GetValueOrDefault(x.ProductCode), x.SumInsured, x.InceptionDate, x.LapseDate, x.EntryAge }),
            claims = claims.Select(c => ClaimViews.Summary(c)),
        };
        if (!User.IsInRole(Roles.Admin)) return Ok(basic);

        var assessments = await _db.RiskAssessments.AsNoTracking().Where(r => r.MemberId == id).OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).ToListAsync();
        var gaps = await _db.CareGaps.AsNoTracking().Where(g => g.MemberId == id && g.Status == "OPEN").ToListAsync();
        var conditions = await _db.Conditions.AsNoTracking().Where(c => c.MemberId == id && c.Chronic).OrderBy(c => c.Start).ToListAsync();
        var codes = _ref.CareGaps.Rules.Select(r => r.TestCode).Append("8480-6").Distinct().ToList();
        var lastObs = (await _db.Observations.AsNoTracking().Where(o => o.MemberId == id && codes.Contains(o.Code)).ToListAsync())
            .GroupBy(o => o.Code).Select(g => g.OrderByDescending(o => o.Date).First()).Select(o => new { o.Code, o.Date, o.Value });
        var consent = await _db.Consents.AsNoTracking().Where(c => c.MemberId == id).ToListAsync();
        var since = _clock.Today.AddDays(-365);
        var encounters = await _db.Encounters.AsNoTracking().Where(e => e.MemberId == id && e.Start >= since).ToListAsync();
        return Ok(new
        {
            basic.member, basic.policies, basic.claims,
            risk = assessments.Select(a => new { a.Id, a.ModelVersion, a.IndexDate, a.Probability, a.Band, topFactors = Json.Parse(a.TopFactorsJson), a.FeatureSnapshotHash, a.Trigger, a.CreatedAt }),
            careGaps = gaps,
            clinical = new
            {
                chronicConditions = conditions.Select(c => new { c.Code, c.Description, c.Start }),
                latestTests = lastObs,
                encountersLast12Months = encounters.GroupBy(e => e.EncounterClass).ToDictionary(g => g.Key, g => g.Count()),
                costLast12Months = encounters.Sum(e => e.CostInr),
            },
            consents = consent.Select(c => new { c.Purpose, c.Granted, c.RecordedAt, c.Source }),
        });
    }

    [HttpPost("{id}/risk")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<IActionResult> Score(string id)
    {
        if (!await _db.Members.AnyAsync(m => m.Id == id)) return NotFound();
        try
        {
            await _pipeline.ScoreMembersAsync(new[] { id }, "manual", UserId);
        }
        catch (Exception ex) when (ex is MlServiceException or HttpRequestException or TaskCanceledException)
        {
            return StatusCode(503, new { error = "scoring service unavailable", detail = ex.Message });
        }
        var latest = await _db.RiskAssessments.AsNoTracking().Where(r => r.MemberId == id).OrderByDescending(r => r.Id).FirstAsync();
        return Ok(new { latest.Probability, latest.Band, latest.ModelVersion, topFactors = Json.Parse(latest.TopFactorsJson) });
    }
}
