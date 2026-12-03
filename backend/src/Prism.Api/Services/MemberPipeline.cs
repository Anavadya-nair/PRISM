using Microsoft.EntityFrameworkCore;
using Prism.Api.Data;
using Prism.Core.CareGaps;

namespace Prism.Api.Services;

/// <summary>
/// Member pipeline: risk prediction (M2), dynamic re-scoring (M8) and care-gap detection with an outreach queue (M3).
/// HARD WALL: nothing in this class is read by ClaimProcessor, the router, premiums or renewals.
/// </summary>
public class MemberPipeline
{
    public const string OutreachPurpose = "PREVENTIVE_OUTREACH";

    private readonly PrismDbContext _db;
    private readonly MlClient _ml;
    private readonly ReferenceData _ref;
    private readonly AuditService _audit;
    private readonly Clock _clock;

    public MemberPipeline(PrismDbContext db, MlClient ml, ReferenceData reference, AuditService audit, Clock clock)
    {
        _db = db; _ml = ml; _ref = reference; _audit = audit; _clock = clock;
    }

    public async Task<RiskScoreRequest> BuildRiskRequestAsync(Member m, DateOnly index, CancellationToken ct = default)
    {
        var from = index.AddDays(-365);
        var enc = await _db.Encounters.AsNoTracking().Where(e => e.MemberId == m.Id && e.Start >= from && e.Start < index)
            .Select(e => new RiskEncounter(e.EncounterClass, e.Start, e.Stop, e.CostInr)).ToListAsync(ct);
        var cond = await _db.Conditions.AsNoTracking().Where(c => c.MemberId == m.Id && c.Start < index)
            .Select(c => new RiskCondition(c.Code, c.Start, c.Chronic)).ToListAsync(ct);
        var obs = await _db.Observations.AsNoTracking().Where(o => o.MemberId == m.Id && o.Date < index)
            .Select(o => new RiskObservation(o.Code, o.Date, o.Value)).ToListAsync(ct);
        var med = await _db.Medications.AsNoTracking().Where(x => x.MemberId == m.Id && x.Start < index && x.Stop >= from)
            .Select(x => new RiskMedication(x.Code, x.Start, x.Stop, x.CostInr)).ToListAsync(ct);
        return new RiskScoreRequest(new RiskMember(m.Id, m.BirthDate, m.Gender), index, new RiskHistory(enc, cond, obs, med));
    }

    public async Task<int> ScoreMembersAsync(IReadOnlyList<string> memberIds, string trigger, string actor, CancellationToken ct = default)
    {
        var index = _clock.Today;
        var stored = 0;
        foreach (var chunk in memberIds.Chunk(200))
        {
            var members = await _db.Members.AsNoTracking().Where(m => chunk.Contains(m.Id) && m.BirthDate < index).ToListAsync(ct);
            var reqs = new List<RiskScoreRequest>();
            foreach (var m in members) reqs.Add(await BuildRiskRequestAsync(m, index, ct));
            if (reqs.Count == 0) continue;
            var results = await _ml.ScoreRiskBatchAsync(reqs, ct);
            foreach (var r in results)
            {
                _db.RiskAssessments.Add(new RiskAssessment
                {
                    MemberId = r.MemberId, ModelVersion = r.ModelVersion, IndexDate = r.IndexDate, Probability = r.Probability, RawScore = r.RawScore,
                    Band = r.Band, TopFactorsJson = Json.Of(r.TopFactors), FeaturesJson = Json.Of(r.Features), FeatureSnapshotHash = r.FeatureSnapshotHash,
                    Trigger = trigger, CreatedAt = _clock.Now,
                });
            }
            if (results.Count > 0 && !await _db.ModelVersions.AnyAsync(v => v.Version == results[0].ModelVersion, ct))
                _db.ModelVersions.Add(new ModelVersionRow { Kind = "risk", Version = results[0].ModelVersion, FirstSeenAt = _clock.Now });
            await _db.SaveChangesAsync(ct);
            stored += results.Count;
        }
        await _audit.AppendAsync(actor, "RISK_SCORED", "Member", memberIds.Count == 1 ? memberIds[0] : "*", new { count = stored, trigger, index });
        return stored;
    }

    /// <summary>Latest assessment per member (one query, grouped in memory).</summary>
    public async Task<Dictionary<string, RiskAssessment>> LatestRiskAsync(IEnumerable<string>? memberIds = null, CancellationToken ct = default)
    {
        var q = _db.RiskAssessments.AsNoTracking();
        if (memberIds is not null)
        {
            var ids = memberIds.ToList();
            q = q.Where(r => ids.Contains(r.MemberId));
        }
        var rows = await q.ToListAsync(ct);
        return rows.GroupBy(r => r.MemberId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).First());
    }

    public record CareGapSummary(int MembersEvaluated, int OpenGaps, int MembersWithGaps, int TasksCreated, int SkippedNoConsent, int SkippedNoRiskScore);

    /// <summary>Re-evaluate care gaps for every member and (re)build the outreach queue for review.</summary>
    public async Task<CareGapSummary> RebuildCareGapsAsync(string actor, CancellationToken ct = default)
    {
        var asOf = _clock.Today;
        var engine = _ref.CareGaps;
        var testCodes = engine.Rules.Select(r => r.TestCode).Distinct().ToList();
        var conds = (await _db.Conditions.AsNoTracking().Where(c => c.Chronic).Select(c => new { c.MemberId, c.Code, c.Start }).ToListAsync(ct))
            .GroupBy(c => c.MemberId).ToDictionary(g => g.Key, g => g.Select(c => new MemberCondition(c.Code, c.Start)).ToList());
        var obs = (await _db.Observations.AsNoTracking().Where(o => testCodes.Contains(o.Code)).Select(o => new { o.MemberId, o.Code, o.Date }).ToListAsync(ct))
            .GroupBy(o => o.MemberId).ToDictionary(g => g.Key, g => g.Select(o => new MemberObservation(o.Code, o.Date)).ToList());

        var open = await _db.CareGaps.Where(g => g.Status == "OPEN").ToListAsync(ct);
        foreach (var g in open) g.Status = "SUPERSEDED";

        var findings = new Dictionary<string, IReadOnlyList<CareGapFinding>>();
        foreach (var (memberId, mc) in conds)
        {
            var f = engine.Evaluate(mc, obs.GetValueOrDefault(memberId) ?? new List<MemberObservation>(), asOf);
            if (f.Count == 0) continue;
            findings[memberId] = f;
            foreach (var x in f)
                _db.CareGaps.Add(new CareGapRow
                {
                    MemberId = memberId, RuleId = x.RuleId, Name = x.Name, ConditionName = x.ConditionName, TestName = x.TestName,
                    LastTestDate = x.LastTestDate, DueDate = x.DueDate, MonthsOverdue = x.MonthsOverdue, Source = x.Source,
                    RuleSetVersion = x.RuleSetVersion, Status = "OPEN", DetectedAt = _clock.Now,
                });
        }

        var risk = await LatestRiskAsync(findings.Keys, ct);
        var consented = (await _db.Consents.AsNoTracking().Where(c => c.Purpose == OutreachPurpose && c.Granted).Select(c => c.MemberId).ToListAsync(ct)).ToHashSet();
        var pending = await _db.OutreachTasks.Where(t => t.Status == "PENDING_REVIEW").ToListAsync(ct);
        _db.OutreachTasks.RemoveRange(pending); // the queue is rebuilt from current gaps and current risk
        int created = 0, noConsent = 0, noRisk = 0;
        foreach (var (memberId, f) in findings)
        {
            // Consent is checked before a task is even created (DPDP Act purpose limitation).
            if (!consented.Contains(memberId)) { noConsent++; continue; }
            if (!risk.TryGetValue(memberId, out var r)) { noRisk++; continue; }
            _db.OutreachTasks.Add(new OutreachTask
            {
                MemberId = memberId, OpenGaps = f.Count, RiskProbability = r.Probability, RiskModelVersion = r.ModelVersion,
                Priority = CareGapEngine.Priority(f.Count, r.Probability),
                ReasonsJson = Json.Of(f.Select(x => new { x.RuleId, x.Name, x.TestName, x.LastTestDate, x.MonthsOverdue, x.Source })),
                CreatedAt = _clock.Now,
            });
            created++;
        }
        await _db.SaveChangesAsync(ct);
        var summary = new CareGapSummary(conds.Count, findings.Values.Sum(f => f.Count), findings.Count, created, noConsent, noRisk);
        await _audit.AppendAsync(actor, "CARE_GAPS_REBUILT", "CareGaps", engine.Version, summary);
        return summary;
    }
}
