using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Prism.Api.Data;
using Prism.Api.Services;

namespace Prism.Api.Controllers;

[ApiController]
[Route("api/risk")]
[Authorize(Roles = Roles.Admin)]
public class RiskController : PrismController
{
    private readonly PrismDbContext _db;
    private readonly MemberPipeline _pipeline;
    private readonly IServiceScopeFactory _scopes;

    public RiskController(PrismDbContext db, MemberPipeline pipeline, IServiceScopeFactory scopes)
    {
        _db = db; _pipeline = pipeline; _scopes = scopes;
    }

    [HttpGet("overview")]
    public async Task<IActionResult> Overview()
    {
        var latest = (await _pipeline.LatestRiskAsync()).Values.ToList();
        var members = await _db.Members.AsNoTracking().ToDictionaryAsync(m => m.Id);
        var gapCounts = (await _db.CareGaps.AsNoTracking().Where(g => g.Status == "OPEN").Select(g => g.MemberId).ToListAsync())
            .GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var hist = Enumerable.Range(0, 20).Select(i => new { from = i * 0.05, to = (i + 1) * 0.05, count = latest.Count(r => r.Probability >= i * 0.05 && (r.Probability < (i + 1) * 0.05 || i == 19)) });
        return Ok(new
        {
            scoredMembers = latest.Count, totalMembers = members.Count,
            modelVersions = latest.Select(r => r.ModelVersion).Distinct(),
            bands = latest.GroupBy(r => r.Band).ToDictionary(g => g.Key, g => g.Count()),
            meanProbability = latest.Count == 0 ? 0 : Math.Round(latest.Average(r => r.Probability), 4),
            histogram = hist,
            topMembers = latest.OrderByDescending(r => r.Probability).Take(25).Select(r => new
            {
                r.MemberId, name = members.TryGetValue(r.MemberId, out var m) ? m.FullName : r.MemberId,
                age = m is null ? 0 : ClaimViews.AgeOn(m.BirthDate, r.IndexDate), r.Probability, r.Band, openGaps = gapCounts.GetValueOrDefault(r.MemberId),
                topFactors = Json.Parse(r.TopFactorsJson),
            }),
            bandByAge = latest.Where(r => members.ContainsKey(r.MemberId)).GroupBy(r =>
            {
                var a = ClaimViews.AgeOn(members[r.MemberId].BirthDate, r.IndexDate);
                return a < 18 ? "0-17" : a < 40 ? "18-39" : a < 60 ? "40-59" : "60+";
            }).OrderBy(g => g.Key).Select(g => new { ageBand = g.Key, n = g.Count(), high = g.Count(r => r.Band == "High"), medium = g.Count(r => r.Band == "Medium"), low = g.Count(r => r.Band == "Low") }),
        });
    }

    /// <summary>Re-score every member in the background (returns immediately).</summary>
    [HttpPost("score-all")]
    public IActionResult ScoreAll()
    {
        var actor = UserId;
        _ = Task.Run(async () =>
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PrismDbContext>();
            var ids = await db.Members.Select(m => m.Id).ToListAsync();
            await scope.ServiceProvider.GetRequiredService<MemberPipeline>().ScoreMembersAsync(ids, "manual batch", actor);
        });
        return Accepted(new { status = "started" });
    }
}

[ApiController]
[Route("api/outreach")]
[Authorize(Roles = Roles.Admin)]
public class OutreachController : PrismController
{
    private readonly PrismDbContext _db;
    private readonly MemberPipeline _pipeline;
    private readonly NotificationService _notify;
    private readonly AuditService _audit;
    private readonly Clock _clock;

    public OutreachController(PrismDbContext db, MemberPipeline pipeline, NotificationService notify, AuditService audit, Clock clock)
    {
        _db = db; _pipeline = pipeline; _notify = notify; _audit = audit; _clock = clock;
    }

    [HttpGet]
    public async Task<IActionResult> Queue(string status = "PENDING_REVIEW", int take = 100)
    {
        var tasks = await _db.OutreachTasks.AsNoTracking().Where(t => t.Status == status).OrderByDescending(t => t.Priority).Take(Math.Clamp(take, 1, 500)).ToListAsync();
        var ids = tasks.Select(t => t.MemberId).ToList();
        var members = await _db.Members.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id);
        var gapsOpen = await _db.CareGaps.CountAsync(g => g.Status == "OPEN");
        return Ok(new
        {
            openGaps = gapsOpen,
            tasks = tasks.Select(t => new
            {
                t.Id, t.MemberId, name = members.TryGetValue(t.MemberId, out var m) ? m.FullName : t.MemberId,
                age = m is null ? 0 : ClaimViews.AgeOn(m.BirthDate, _clock.Today), t.Priority, t.OpenGaps, t.RiskProbability, t.RiskModelVersion,
                reasons = Json.Parse(t.ReasonsJson), t.Status, t.ReviewedBy, t.ReviewNote, t.ReviewedAt, t.CreatedAt,
            }),
        });
    }

    [HttpPost("rebuild")]
    public async Task<IActionResult> Rebuild() => Ok(await _pipeline.RebuildCareGapsAsync(UserId));

    public record ReviewDto(bool Approve, string? Note);

    /// <summary>Human review before anything reaches the member. Consent is re-checked at approval time.</summary>
    [HttpPost("{id:long}/review")]
    public async Task<IActionResult> Review(long id, ReviewDto dto)
    {
        var t = await _db.OutreachTasks.FirstOrDefaultAsync(x => x.Id == id);
        if (t is null) return NotFound();
        if (t.Status != "PENDING_REVIEW") return Problem400("task already reviewed");
        var consent = await _db.Consents.AnyAsync(c => c.MemberId == t.MemberId && c.Purpose == MemberPipeline.OutreachPurpose && c.Granted);
        if (dto.Approve && !consent) return Problem400("member has withdrawn consent for preventive outreach");
        t.Status = dto.Approve ? "APPROVED" : "REJECTED";
        t.ReviewedBy = $"{UserName} ({UserId})";
        t.ReviewNote = dto.Note;
        t.ReviewedAt = _clock.Now;
        if (dto.Approve)
            _notify.ToMember(t.MemberId, "Preventive health reminder",
                "Some routine check-ups may be due. Open Reminders to see which tests your doctor may want to schedule. This is not medical advice.", "/reminders");
        await _db.SaveChangesAsync();
        await _audit.AppendAsync(UserId, dto.Approve ? "OUTREACH_APPROVED" : "OUTREACH_REJECTED", "OutreachTask", t.Id.ToString(), new { t.MemberId, dto.Note });
        return Ok(new { t.Id, t.Status });
    }
}

[ApiController]
[Route("api/admin")]
[Authorize(Roles = Roles.Admin)]
public class AdminController : PrismController
{
    private readonly PrismDbContext _db;
    private readonly AuditService _audit;
    private readonly MlClient _ml;
    private readonly UserManager<AppUser> _users;
    private readonly ReferenceData _ref;

    public AdminController(PrismDbContext db, AuditService audit, MlClient ml, UserManager<AppUser> users, ReferenceData reference)
    {
        _db = db; _audit = audit; _ml = ml; _users = users; _ref = reference;
    }

    [HttpGet("settings")]
    public async Task<IActionResult> Settings() => Ok(await _db.Settings.AsNoTracking().OrderBy(s => s.Key).ToListAsync());

    public record SettingDto(string Value);

    [HttpPut("settings/{key}")]
    public async Task<IActionResult> SetSetting(string key, SettingDto dto)
    {
        var s = await _db.Settings.FirstOrDefaultAsync(x => x.Key == key);
        if (s is null) return NotFound();
        var valid = key switch
        {
            SettingsService.FraudThreshold => double.TryParse(dto.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d is > 0 and <= 1,
            SettingsService.SeniorValueThreshold => decimal.TryParse(dto.Value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var m) && m > 0,
            SettingsService.DocumentTimeoutDays => int.TryParse(dto.Value, out var i) && i is > 0 and <= 365,
            SettingsService.RescoreOnAdmission => bool.TryParse(dto.Value, out _),
            _ => false,
        };
        if (!valid) return Problem400("invalid value for this setting");
        var old = s.Value;
        s.Value = dto.Value;
        s.UpdatedAt = DateTimeOffset.UtcNow;
        s.UpdatedBy = UserId;
        await _db.SaveChangesAsync();
        await _audit.AppendAsync(UserId, "SETTING_CHANGED", "Setting", key, new { old, @new = dto.Value });
        return Ok(s);
    }

    [HttpGet("policy-versions")]
    public async Task<IActionResult> PolicyVersions() =>
        Ok(await _db.PolicyVersions.AsNoTracking().Include(v => v.Rules).OrderBy(v => v.ProductCode).ThenBy(v => v.EffectiveFrom)
            .Select(v => new { v.Id, v.ProductCode, v.ProductName, v.Version, v.EffectiveFrom, rules = v.Rules.OrderBy(r => r.Clause).ThenBy(r => r.Key).Select(r => new { r.Key, r.Value, r.Clause }) })
            .ToListAsync());

    [HttpGet("packages")]
    public async Task<IActionResult> Packages() => Ok(await _db.PackageRates.AsNoTracking().OrderBy(p => p.Specialty).ToListAsync());

    [HttpGet("models")]
    public async Task<IActionResult> Models() => Ok(new
    {
        registered = await _db.ModelVersions.AsNoTracking().OrderByDescending(m => m.FirstSeenAt).ToListAsync(),
        live = await _ml.ModelsAsync(),
    });

    [HttpGet("audit")]
    public async Task<IActionResult> Audit(string? action, string? entityId, int page = 1, int pageSize = 50)
    {
        pageSize = Math.Clamp(pageSize, 1, 200);
        var q = _db.AuditLog.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(action)) q = q.Where(a => a.Action == action);
        if (!string.IsNullOrWhiteSpace(entityId)) q = q.Where(a => a.EntityId == entityId);
        var total = await q.CountAsync();
        var rows = await q.OrderByDescending(a => a.Seq).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        return Ok(new PageResult<AuditLogRow>(rows, total, page, pageSize));
    }

    [HttpGet("audit/verify")]
    public async Task<IActionResult> Verify() => Ok(await _audit.VerifyAsync());

    [HttpGet("users")]
    public async Task<IActionResult> Users()
    {
        var list = await _db.Users.AsNoTracking().OrderBy(u => u.Email).ToListAsync();
        var result = new List<object>();
        foreach (var u in list) result.Add(new { u.Id, u.Email, u.FullName, u.MemberId, roles = await _users.GetRolesAsync(u), u.LockoutEnd });
        return Ok(result);
    }

    public record CreateUserDto(string Email, string FullName, string Role, string Password, string? MemberId);

    [HttpPost("users")]
    public async Task<IActionResult> CreateUser(CreateUserDto dto)
    {
        if (!Roles.All.Contains(dto.Role)) return Problem400("unknown role");
        if (dto.Role == Roles.Policyholder && (dto.MemberId is null || !await _db.Members.AnyAsync(m => m.Id == dto.MemberId)))
            return Problem400("policyholder accounts must be linked to an existing member");
        var u = new AppUser { UserName = dto.Email, Email = dto.Email, EmailConfirmed = true, FullName = dto.FullName, MemberId = dto.Role == Roles.Policyholder ? dto.MemberId : null };
        var res = await _users.CreateAsync(u, dto.Password);
        if (!res.Succeeded) return Problem400(string.Join("; ", res.Errors.Select(e => e.Description)));
        await _users.AddToRoleAsync(u, dto.Role);
        await _audit.AppendAsync(UserId, "USER_CREATED", "User", u.Id, new { dto.Email, dto.Role });
        return Ok(new { u.Id, u.Email, dto.Role });
    }

    [HttpGet("dashboard")]
    public async Task<IActionResult> Dashboard() => Ok(new
    {
        members = await _db.Members.CountAsync(),
        policies = await _db.Policies.CountAsync(),
        claims = await _db.Claims.CountAsync(),
        auditRows = await _db.AuditLog.CountAsync(),
        riskAssessments = await _db.RiskAssessments.CountAsync(),
        openCareGaps = await _db.CareGaps.CountAsync(g => g.Status == "OPEN"),
        pendingOutreach = await _db.OutreachTasks.CountAsync(t => t.Status == "PENDING_REVIEW"),
        ruleVersions = _ref.Catalog.Versions.Select(v => v.Version),
        careGapRules = _ref.CareGaps.Version,
        ml = await _ml.HealthAsync(),
    });
}

[ApiController]
[Route("api/health")]
public class HealthController : PrismController
{
    private readonly PrismDbContext _db;
    private readonly MlClient _ml;
    public HealthController(PrismDbContext db, MlClient ml) { _db = db; _ml = ml; }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Get()
    {
        var dbOk = await _db.Database.CanConnectAsync();
        var ml = await _ml.HealthAsync();
        return Ok(new { status = dbOk ? "ok" : "degraded", database = dbOk, mlService = ml is not null, riskModel = ml?.RiskModel, fraudModel = ml?.FraudModel });
    }
}
