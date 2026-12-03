using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Prism.Api.Data;
using Prism.Api.Services;
using Prism.Core.Adjudication;
using Prism.Core.Workflow;

namespace Prism.Api.Controllers;

[ApiController]
[Route("api/claims")]
[Authorize(Roles = $"{Roles.ClaimsOfficer},{Roles.FraudAnalyst},{Roles.Admin}")]
public class ClaimsController : PrismController
{
    private readonly PrismDbContext _db;
    private readonly ReferenceData _ref;
    private readonly ClaimProcessor _processor;
    private readonly ClaimIntake _intake;
    private readonly AuditService _audit;

    public ClaimsController(PrismDbContext db, ReferenceData reference, ClaimProcessor processor, ClaimIntake intake, AuditService audit)
    {
        _db = db; _ref = reference; _processor = processor; _intake = intake; _audit = audit;
    }

    [HttpGet]
    public async Task<IActionResult> List(string? state, string? search, int page = 1, int pageSize = 25)
    {
        pageSize = Math.Clamp(pageSize, 1, 100);
        var q = _db.Claims.AsNoTracking().Include(c => c.Provider).Include(c => c.Member).AsQueryable();
        if (!string.IsNullOrWhiteSpace(state) && Enum.TryParse<ClaimState>(state, true, out var s)) q = q.Where(c => c.State == s);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var t = search.Trim();
            q = q.Where(c => c.ClaimNumber.Contains(t) || c.Id.Contains(t) || c.Member!.LastName.Contains(t) || c.Member.FirstName.Contains(t) || c.PackageCode.Contains(t));
        }
        var total = await q.CountAsync();
        var rows = await q.OrderByDescending(c => c.SubmittedOn).ThenByDescending(c => c.ClaimNumber).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        var ids = rows.Select(r => r.Id).ToList();
        var scores = (await _db.FraudScores.AsNoTracking().Where(f => ids.Contains(f.ClaimId)).ToListAsync())
            .GroupBy(f => f.ClaimId).ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.Id).First().CombinedScore);
        return Ok(new PageResult<object>(rows.Select(c => ClaimViews.Summary(c, c.Member?.FullName, scores.TryGetValue(c.Id, out var sc) ? sc : null)).ToList(), total, page, pageSize));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id)
    {
        var d = await ClaimViews.DetailAsync(_db, _ref, id, includeFraud: true);
        return d is null ? NotFound() : Ok(d);
    }

    public record DecisionDto(string Decision, decimal? PayableAmount, string Reason, string? ClauseId);

    [HttpPost("{id}/decision")]
    [Authorize(Roles = $"{Roles.ClaimsOfficer},{Roles.FraudAnalyst},{Roles.Admin}")]
    public async Task<IActionResult> Decide(string id, DecisionDto dto)
    {
        try
        {
            var (ok, error) = await _processor.HumanDecisionAsync(id, UserId, UserName, PrimaryRole, dto.Decision, dto.PayableAmount, dto.Reason ?? "", dto.ClauseId);
            return ok ? Ok(await ClaimViews.DetailAsync(_db, _ref, id, includeFraud: true)) : Problem400(error!);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { error = "the claim changed while you were deciding; reload and try again" });
        }
    }

    /// <summary>Cashless / TPA intake by staff on behalf of a hospital.</summary>
    [HttpPost("intake")]
    [Authorize(Roles = $"{Roles.ClaimsOfficer},{Roles.Admin}")]
    public async Task<IActionResult> Intake(SubmitClaimDto dto, [FromServices] IValidator<SubmitClaimDto> validator)
    {
        var v = await validator.ValidateAsync(dto);
        if (!v.IsValid) return BadRequest(new { error = "validation failed", details = v.Errors.Select(e => new { e.PropertyName, e.ErrorMessage }) });
        if (string.IsNullOrWhiteSpace(dto.MemberId)) return Problem400("memberId is required for intake");
        var (claim, created, error) = await _intake.CreateAsync(dto, dto.MemberId, "INTAKE", UserId);
        if (error is not null) return Problem400(error);
        return created ? CreatedAtAction(nameof(Get), new { id = claim!.Id }, new { claim!.Id, claim.ClaimNumber })
                       : Ok(new { claim!.Id, claim.ClaimNumber, idempotentReplay = true });
    }

    /// <summary>Retry scoring now for a claim waiting in Adjudicated (e.g. after the ML service was down).</summary>
    [HttpPost("{id}/retry")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<IActionResult> Retry(string id)
    {
        var c = await _db.Claims.FirstOrDefaultAsync(x => x.Id == id);
        if (c is null) return NotFound();
        if (c.State != ClaimState.Adjudicated && c.State != ClaimState.Received) return Problem400($"nothing to retry in state {c.State}");
        c.NextAttemptAt = null;
        await _db.SaveChangesAsync();
        var outcome = await _processor.ProcessAsync(id);
        return Ok(outcome);
    }

    /// <summary>Workflow metrics: straight-through processing rate and decision latency (objective: 1-hour cashless).</summary>
    [HttpGet("stats")]
    public async Task<IActionResult> Stats()
    {
        var byState = (await _db.Claims.AsNoTracking().GroupBy(c => c.State).Select(g => new { State = g.Key, Count = g.Count() }).ToListAsync())
            .ToDictionary(x => x.State.ToString(), x => x.Count);
        var decisions = await _db.ClaimDecisions.AsNoTracking().ToListAsync();
        var firstSeen = (await _db.ClaimStateHistory.AsNoTracking().Where(h => h.FromState == null).Select(h => new { h.ClaimId, h.At }).ToListAsync())
            .GroupBy(h => h.ClaimId).ToDictionary(g => g.Key, g => g.Min(x => x.At));
        var auto = decisions.Where(d => d.Automated).ToList();
        var finals = decisions.GroupBy(d => d.ClaimId).Select(g => g.OrderBy(d => d.Id).Last()).ToList();
        var latencies = auto.Where(d => firstSeen.ContainsKey(d.ClaimId)).Select(d => (d.DecidedAt - firstSeen[d.ClaimId]).TotalSeconds).OrderBy(x => x).ToList();
        double P(double q) => latencies.Count == 0 ? 0 : latencies[Math.Min(latencies.Count - 1, (int)Math.Ceiling(q * latencies.Count) - 1)];
        var inReview = byState.GetValueOrDefault(nameof(ClaimState.FraudReview)) + byState.GetValueOrDefault(nameof(ClaimState.SeniorReview));
        var paid = await _db.Claims.AsNoTracking().Where(c => c.State == ClaimState.Approved || c.State == ClaimState.PartiallyApproved)
            .Select(c => new { c.ClaimedAmount, c.FinalPayableAmount }).ToListAsync();
        return Ok(new
        {
            byState,
            total = byState.Values.Sum(),
            finalised = finals.Count,
            automated = finals.Count(d => d.Automated),
            // Denominator = every claim that has been routed: decided, or waiting in a human review queue.
            routed = finals.Count + inReview,
            straightThroughRate = finals.Count + inReview == 0 ? 0 : Math.Round((double)finals.Count(d => d.Automated) / (finals.Count + inReview), 4),
            humanOverrides = finals.Count(d => d.OverridesEngine),
            decisionLatencySeconds = new { p50 = Math.Round(P(0.5), 2), p95 = Math.Round(P(0.95), 2), max = Math.Round(latencies.LastOrDefault(), 2), n = latencies.Count, cashlessTargetSeconds = 3600 },
            amounts = new { claimed = paid.Sum(p => p.ClaimedAmount), payable = paid.Sum(p => p.FinalPayableAmount ?? 0) },
            waitingForFraudScore = await _db.Claims.CountAsync(c => c.State == ClaimState.Adjudicated),
        });
    }
}

[ApiController]
[Route("api/fraud")]
[Authorize(Roles = $"{Roles.FraudAnalyst},{Roles.Admin}")]
public class FraudController : PrismController
{
    private readonly PrismDbContext _db;
    private readonly ReferenceData _ref;
    public FraudController(PrismDbContext db, ReferenceData reference) { _db = db; _ref = reference; }

    [HttpGet("queue")]
    public async Task<IActionResult> Queue()
    {
        var claims = await _db.Claims.AsNoTracking().Include(c => c.Provider).Include(c => c.Member).Where(c => c.State == ClaimState.FraudReview).ToListAsync();
        var ids = claims.Select(c => c.Id).ToList();
        var scores = (await _db.FraudScores.AsNoTracking().Where(f => ids.Contains(f.ClaimId)).ToListAsync())
            .GroupBy(f => f.ClaimId).ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.Id).First());
        return Ok(claims.Select(c =>
        {
            var f = scores.GetValueOrDefault(c.Id);
            return new
            {
                summary = ClaimViews.Summary(c, c.Member?.FullName, f?.CombinedScore),
                combinedScore = f?.CombinedScore, anomalyPercentile = f?.AnomalyPercentile, hardRule = f?.HardRule ?? false,
                triggeredRules = f is null ? default : Json.Parse(f.TriggeredRulesJson),
            };
        }).OrderByDescending(x => x.hardRule).ThenByDescending(x => x.combinedScore));
    }

    [HttpGet("summary")]
    public async Task<IActionResult> Summary()
    {
        var all = await _db.FraudScores.AsNoTracking().ToListAsync();
        var latest = all.GroupBy(f => f.ClaimId).Select(g => g.OrderByDescending(f => f.Id).First()).ToList();
        var ruleCounts = latest.SelectMany(f => Json.Parse(f.TriggeredRulesJson).EnumerateArray().Select(r => r.GetProperty("ruleId").GetString()!))
            .GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var hist = Enumerable.Range(0, 10).Select(i => new
        {
            from = i / 10.0, to = (i + 1) / 10.0,
            count = latest.Count(f => f.CombinedScore >= i / 10.0 && (f.CombinedScore < (i + 1) / 10.0 || (i == 9 && f.CombinedScore <= 1.0))),
        });
        return Ok(new
        {
            scored = latest.Count, flagged = latest.Count(f => f.CombinedScore >= f.ThresholdInForce || f.HardRule),
            threshold = latest.LastOrDefault()?.ThresholdInForce, modelVersions = latest.Select(f => f.ModelVersion).Distinct(),
            ruleCounts, histogram = hist,
        });
    }

    /// <summary>Provider analytics (advanced tier): monthly billing compared with the provider's peer group (specialty + city tier).</summary>
    [HttpGet("providers")]
    public async Task<IActionResult> Providers()
    {
        var providers = await _db.Providers.AsNoTracking().ToListAsync();
        var claims = await _db.Claims.AsNoTracking().Select(c => new { c.ProviderId, c.AdmissionDate, c.ClaimedAmount, c.PackageCode, c.State }).ToListAsync();
        var flagged = (await _db.FraudScores.AsNoTracking().Select(f => new { f.ClaimId, f.CombinedScore, f.ThresholdInForce, f.HardRule }).ToListAsync())
            .Where(f => f.HardRule || f.CombinedScore >= f.ThresholdInForce).Select(f => f.ClaimId).ToHashSet();
        var claimProv = await _db.Claims.AsNoTracking().Select(c => new { c.Id, c.ProviderId }).ToListAsync();
        var flaggedByProv = claimProv.Where(c => flagged.Contains(c.Id)).GroupBy(c => c.ProviderId).ToDictionary(g => g.Key, g => g.Count());

        var stats = providers.Select(p =>
        {
            var pc = claims.Where(c => c.ProviderId == p.Id).ToList();
            var monthly = pc.GroupBy(c => (c.AdmissionDate.Year, c.AdmissionDate.Month)).Select(g => g.Count()).ToList();
            return new
            {
                p, n = pc.Count, maxMonth = monthly.DefaultIfEmpty(0).Max(), avgMonth = monthly.Count == 0 ? 0 : monthly.Average(),
                mean = pc.Count == 0 ? 0m : pc.Average(c => c.ClaimedAmount),
                highValueShare = pc.Count == 0 ? 0 : pc.Count(c => _ref.Catalog.Packages.TryGetValue(c.PackageCode, out var k) && k.BaseRateInr >= 100_000m) / (double)pc.Count,
            };
        }).Where(s => s.n > 0).ToList();

        double Z(double v, IEnumerable<double> peers)
        {
            var arr = peers.ToList();
            if (arr.Count < 2) return 0;
            var mu = arr.Average();
            var sd = Math.Sqrt(arr.Sum(x => (x - mu) * (x - mu)) / arr.Count);
            return sd < 1e-9 ? 0 : Math.Round((v - mu) / sd, 2);
        }
        var result = stats.Select(s =>
        {
            var peers = stats.Where(o => o.p.Specialty == s.p.Specialty && o.p.Tier == s.p.Tier).ToList();
            return new
            {
                s.p.Id, s.p.Name, s.p.City, s.p.Specialty, s.p.Tier, s.p.Network, claims = s.n, maxMonthClaims = s.maxMonth,
                avgMonthClaims = Math.Round(s.avgMonth, 2), meanAmount = Math.Round(s.mean, 2), highValueShare = Math.Round(s.highValueShare, 3),
                flaggedClaims = flaggedByProv.GetValueOrDefault(s.p.Id), peerGroupSize = peers.Count,
                maxMonthZ = Z(s.maxMonth, peers.Select(o => (double)o.maxMonth)),
                meanAmountZ = Z((double)s.mean, peers.Select(o => (double)o.mean)),
                highValueShareZ = Z(s.highValueShare, peers.Select(o => o.highValueShare)),
            };
        }).OrderByDescending(x => Math.Max(x.maxMonthZ, Math.Max(x.meanAmountZ, x.highValueShareZ))).ToList();
        return Ok(result);
    }
}
