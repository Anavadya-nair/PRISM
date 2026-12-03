using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Prism.Api.Data;
using Prism.Core.Audit;
using Prism.Core.CareGaps;
using Prism.Core.Policy;

namespace Prism.Api.Services;

public static class Roles
{
    public const string Policyholder = "Policyholder";
    public const string ClaimsOfficer = "ClaimsOfficer";
    public const string FraudAnalyst = "FraudAnalyst";
    public const string Admin = "Admin";
    public static readonly string[] All = { Policyholder, ClaimsOfficer, FraudAnalyst, Admin };
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static string Of(object? o) => JsonSerializer.Serialize(o, Options);
    public static JsonElement Parse(string s) => JsonDocument.Parse(string.IsNullOrEmpty(s) ? "null" : s).RootElement.Clone();
}

/// <summary>"Today" for the system. Configurable so that demos and tests are reproducible.</summary>
public class Clock
{
    private readonly DateOnly? _fixed;
    public Clock(IConfiguration cfg)
    {
        var v = cfg["Clock:Today"];
        _fixed = string.IsNullOrWhiteSpace(v) ? null : DateOnly.Parse(v, CultureInfo.InvariantCulture);
    }
    public DateOnly Today => _fixed ?? DateOnly.FromDateTime(DateTime.UtcNow);
    public DateTimeOffset Now => DateTimeOffset.UtcNow;
}

public class SettingsService
{
    public const string FraudThreshold = "Fraud.Threshold";
    public const string SeniorValueThreshold = "Routing.SeniorReviewValueThreshold";
    public const string DocumentTimeoutDays = "Documents.TimeoutDays";
    public const string RescoreOnAdmission = "Risk.RescoreOnNewAdmission";

    public static readonly (string Key, string Value, string Description)[] Defaults =
    {
        (FraudThreshold, "0.8619", "Combined fraud score at or above which a claim goes to fraud review. Set from the fraud model's capacity-based threshold (flags ~5% of volume)."),
        (SeniorValueThreshold, "200000", "Claims with a claimed amount above this go to senior review."),
        (DocumentTimeoutDays, "30", "Claims still awaiting documents this many days after submission are closed as incomplete."),
        (RescoreOnAdmission, "true", "Re-run the risk model for a member when one of their new claims is finalised (dynamic re-scoring)."),
    };

    private readonly PrismDbContext _db;
    public SettingsService(PrismDbContext db) => _db = db;

    public async Task<string> GetAsync(string key)
    {
        var s = await _db.Settings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key);
        return s?.Value ?? Defaults.First(d => d.Key == key).Value;
    }

    public async Task<double> GetDoubleAsync(string key) => double.Parse(await GetAsync(key), CultureInfo.InvariantCulture);
    public async Task<decimal> GetDecimalAsync(string key) => decimal.Parse(await GetAsync(key), CultureInfo.InvariantCulture);
    public async Task<bool> GetBoolAsync(string key) => bool.Parse(await GetAsync(key));
}

/// <summary>Appends to the hash-chained audit log. Callers add the row inside their own transaction.</summary>
public class AuditService
{
    private readonly PrismDbContext _db;
    public AuditService(PrismDbContext db) => _db = db;

    /// <summary>
    /// Appends an audit row and saves (inside the caller's transaction, if any). The chain cannot fork: Seq is the
    /// primary key, so two concurrent appends that read the same tail collide and the loser retries on the new tail.
    /// (No in-process lock: a lock here would deadlock against the database's own write lock.)
    /// </summary>
    public async Task AppendAsync(string actor, string action, string entityType, string entityId, object? payload)
    {
        var body = payload is string s ? s : Json.Of(payload);
        for (var attempt = 1; ; attempt++)
        {
            var last = await _db.AuditLog.AsNoTracking().OrderByDescending(a => a.Seq).Select(a => new { a.Seq, a.Hash }).FirstOrDefaultAsync();
            var seq = (last?.Seq ?? 0) + 1;
            var prev = last?.Hash ?? HashChain.Genesis;
            var at = DateTimeOffset.UtcNow;
            var row = new AuditLogRow
            {
                Seq = seq, At = at, Actor = actor, Action = action, EntityType = entityType, EntityId = entityId, Payload = body,
                PrevHash = prev, Hash = HashChain.Compute(seq, at, actor, action, entityType, entityId, body, prev),
            };
            _db.AuditLog.Add(row);
            try
            {
                await _db.SaveChangesAsync();
                return;
            }
            catch (DbUpdateException) when (attempt < 8)
            {
                _db.Entry(row).State = EntityState.Detached;
                await Task.Delay(Random.Shared.Next(5, 40));
            }
        }
    }

    public async Task<ChainVerification> VerifyAsync()
    {
        var rows = await _db.AuditLog.AsNoTracking().OrderBy(a => a.Seq).ToListAsync();
        return HashChain.Verify(rows.Select(r => new AuditRecord(r.Seq, r.At, r.Actor, r.Action, r.EntityType, r.EntityId, r.Payload, r.PrevHash, r.Hash)));
    }
}

public class NotificationService
{
    private readonly PrismDbContext _db;
    public NotificationService(PrismDbContext db) => _db = db;

    public void ToMember(string memberId, string title, string body, string? link = null) =>
        _db.Notifications.Add(new Notification { MemberId = memberId, Title = title, Body = body, Link = link, CreatedAt = DateTimeOffset.UtcNow });
}

/// <summary>Builds the rule catalogue from the policy-rule configuration rows in the database (cached).</summary>
public class ReferenceData
{
    private readonly IServiceScopeFactory _scopes;
    private readonly string _referenceDir;
    private Catalog? _catalog;
    private readonly object _lock = new();

    public ReferenceData(IServiceScopeFactory scopes, IWebHostEnvironment env)
    {
        _scopes = scopes;
        _referenceDir = Path.Combine(AppContext.BaseDirectory, "Reference");
        CareGaps = new CareGapEngine(CareGapRuleSet.Load(Path.Combine(_referenceDir, "care_gap_rules.json")));
        FileCatalog = Catalog.Load(_referenceDir);
    }

    public string ReferenceDir => _referenceDir;
    public CareGapEngine CareGaps { get; }
    /// <summary>The shared reference files (used to seed the configuration rows).</summary>
    public Catalog FileCatalog { get; }

    public Catalog Catalog
    {
        get
        {
            if (_catalog is not null) return _catalog;
            lock (_lock)
            {
                if (_catalog is not null) return _catalog;
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<PrismDbContext>();
                var versions = db.PolicyVersions.AsNoTracking().Include(v => v.Rules).ToList();
                var packages = db.PackageRates.AsNoTracking().ToList();
                if (versions.Count == 0 || packages.Count == 0) return FileCatalog;
                _catalog = new Catalog(
                    versions.Select(v => new RuleSet(v.ProductCode, v.Version, v.EffectiveFrom, v.Rules.Select(r => new PolicyRule(r.Key, r.Value, r.Clause)))),
                    packages.Select(p => new PackageRate(p.Code, p.Description, p.Specialty, p.Kind, p.BaseRateInr, p.TypicalLos, p.IcuDays,
                        p.ImplantInr, p.IsAccident, p.ProcedureCode, p.AllowedDiagnoses.Split(';'), p.SpecificDiseaseWaiting)),
                    FileCatalog.RequiredDocuments, FileCatalog.PedRelated,
                    versions.GroupBy(v => v.ProductCode).ToDictionary(g => g.Key, g => g.First().ProductName));
                return _catalog;
            }
        }
    }

    public void Invalidate() { lock (_lock) _catalog = null; }
}
