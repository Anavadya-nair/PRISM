using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Prism.Api.Services;
using Prism.Core.Workflow;

namespace Prism.Api.Data;

/// <summary>
/// First-start initialisation: schema, roles, demo users, policy-rule configuration rows, settings, and (if present)
/// the demo dataset exported by `python -m prism_ml.pipeline seed` (data/generated/seed/*.csv).
/// Seeded claims enter as Received and are processed by the worker exactly like new claims.
/// </summary>
public class DataSeeder
{
    private readonly PrismDbContext _db;
    private readonly UserManager<AppUser> _users;
    private readonly RoleManager<IdentityRole> _roles;
    private readonly ReferenceData _ref;
    private readonly AuditService _audit;
    private readonly IConfiguration _cfg;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<DataSeeder> _log;

    public DataSeeder(PrismDbContext db, UserManager<AppUser> users, RoleManager<IdentityRole> roles, ReferenceData reference,
        AuditService audit, IConfiguration cfg, IWebHostEnvironment env, ILogger<DataSeeder> log)
    {
        _db = db; _users = users; _roles = roles; _ref = reference; _audit = audit; _cfg = cfg; _env = env; _log = log;
    }

    public async Task RunAsync()
    {
        await _db.Database.EnsureCreatedAsync();
        if (_db.Database.IsSqlite())
            await _db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;"); // readers do not block the writer
        foreach (var r in Roles.All)
            if (!await _roles.RoleExistsAsync(r)) await _roles.CreateAsync(new IdentityRole(r));

        if (!await _db.PolicyVersions.AnyAsync()) await SeedPolicyConfigAsync();
        foreach (var (key, value, desc) in SettingsService.Defaults)
            if (!await _db.Settings.AnyAsync(s => s.Key == key))
                _db.Settings.Add(new SystemSetting { Key = key, Value = value, Description = desc, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = "seed" });
        await _db.SaveChangesAsync();

        var seedDir = Path.GetFullPath(Path.Combine(_env.ContentRootPath, _cfg["Seed:Directory"] ?? "../../../data/generated/seed"));
        if (!await _db.Members.AnyAsync())
        {
            if (File.Exists(Path.Combine(seedDir, "members.csv"))) await SeedDatasetAsync(seedDir);
            else _log.LogWarning("No seed data at {Dir}. Run `python -m prism_ml.pipeline all` in ml-service, then restart.", seedDir);
        }
        await SeedUsersAsync();
    }

    private async Task SeedPolicyConfigAsync()
    {
        var products = Prism.Core.Policy.Catalog.ReadProducts(Path.Combine(_ref.ReferenceDir, "policy_products.json"));
        foreach (var p in products)
            foreach (var v in p.Versions)
                _db.PolicyVersions.Add(new PolicyVersion
                {
                    ProductCode = p.ProductCode, ProductName = p.Name, Version = v.Version,
                    EffectiveFrom = DateOnly.Parse(v.EffectiveFrom, CultureInfo.InvariantCulture),
                    Rules = v.Rules.Select(r => new PolicyRuleRow { Key = r.Key, Value = r.Value, Clause = r.Clause }).ToList(),
                });
        foreach (var pk in _ref.FileCatalog.Packages.Values)
            _db.PackageRates.Add(new PackageRateRow
            {
                Code = pk.Code, Description = pk.Description, Specialty = pk.Specialty, Kind = pk.Kind, BaseRateInr = pk.BaseRateInr,
                TypicalLos = pk.TypicalLos, IcuDays = pk.IcuDays, ImplantInr = pk.ImplantInr, IsAccident = pk.IsAccident,
                ProcedureCode = pk.ProcedureCode, AllowedDiagnoses = string.Join(';', pk.AllowedDiagnoses), SpecificDiseaseWaiting = pk.SpecificDiseaseWaiting,
            });
        await _db.SaveChangesAsync();
        _ref.Invalidate();
    }

    private async Task SeedUsersAsync()
    {
        var pwd = _cfg["Seed:DemoPassword"] ?? "Prism@2026";
        async Task Ensure(string email, string name, string role, string? memberId = null)
        {
            if (await _users.FindByEmailAsync(email) is not null) return;
            var u = new AppUser { UserName = email, Email = email, EmailConfirmed = true, FullName = name, MemberId = memberId };
            var res = await _users.CreateAsync(u, pwd);
            if (!res.Succeeded) throw new InvalidOperationException(string.Join("; ", res.Errors.Select(e => e.Description)));
            await _users.AddToRoleAsync(u, role);
        }
        await Ensure("admin@prism.local", "Asha Admin", Roles.Admin);
        await Ensure("officer@prism.local", "Omkar Officer", Roles.ClaimsOfficer);
        await Ensure("analyst@prism.local", "Anika Analyst", Roles.FraudAnalyst);

        // Three policyholder logins, linked to members who have claims.
        var memberIds = await _db.Claims.GroupBy(c => c.MemberId).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => g.Key).Take(3).ToListAsync();
        for (var i = 0; i < memberIds.Count; i++)
        {
            var m = await _db.Members.FirstAsync(x => x.Id == memberIds[i]);
            await Ensure($"member{i + 1}@prism.local", m.FullName, Roles.Policyholder, m.Id);
        }
    }

    // ---------------- CSV dataset ----------------
    private static IEnumerable<Func<string, string>> Rows(string path)
    {
        using var reader = new StreamReader(path);
        var header = Csv.ParseLine(reader.ReadLine() ?? "");
        var index = header.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i);
        while (Csv.ReadRecord(reader) is { } fields)
        {
            var f = fields;
            yield return name => index.TryGetValue(name, out var i) && i < f.Count ? f[i] : "";
        }
    }

    private static DateOnly D(string s) => DateOnly.ParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly? DN(string s) => string.IsNullOrWhiteSpace(s) ? null : D(s);
    private static decimal M(string s) => string.IsNullOrWhiteSpace(s) ? 0m : Math.Round(decimal.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture), 2);
    private static int I(string s) => (int)double.Parse(s, CultureInfo.InvariantCulture);
    private static bool B(string s) => s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";

    private async Task SeedDatasetAsync(string dir)
    {
        _log.LogInformation("Seeding demo dataset from {Dir}", dir);
        _db.ChangeTracker.AutoDetectChangesEnabled = false;
        string F(string n) => Path.Combine(dir, n);
        async Task Flush() { await _db.SaveChangesAsync(); _db.ChangeTracker.Clear(); }

        foreach (var r in Rows(F("providers.csv")))
            _db.Providers.Add(new Provider { Id = r("provider_id"), Name = r("name"), City = r("city"), State = r("state"), Tier = I(r("tier")), Specialty = r("specialty"), Network = B(r("network")) });
        foreach (var r in Rows(F("members.csv")))
        {
            _db.Members.Add(new Member { Id = r("member_id"), FirstName = r("first_name"), LastName = r("last_name"), Gender = r("gender"), BirthDate = D(r("birth_date")), City = r("city"), State = r("state"), Tier = I(r("tier")) });
            _db.Consents.Add(new Consent { MemberId = r("member_id"), Purpose = "CLAIMS_PROCESSING", Granted = true, RecordedAt = DateTimeOffset.UtcNow, Source = "policy proposal form" });
            // ~75% opted in to preventive outreach at purchase (deterministic from the id).
            var optIn = SHA256.HashData(Encoding.UTF8.GetBytes(r("member_id")))[0] < 192;
            _db.Consents.Add(new Consent { MemberId = r("member_id"), Purpose = MemberPipeline.OutreachPurpose, Granted = optIn, RecordedAt = DateTimeOffset.UtcNow, Source = "policy proposal form" });
        }
        await Flush();
        foreach (var r in Rows(F("policies.csv")))
            _db.Policies.Add(new Policy { Id = r("policy_id"), PolicyNumber = r("policy_number"), MemberId = r("member_id"), ProductCode = r("product_code"), SumInsured = M(r("sum_insured")), InceptionDate = D(r("inception_date")), LapseDate = DN(r("lapse_date")), EntryAge = I(r("entry_age")) });
        foreach (var r in Rows(F("ped_declarations.csv")))
            _db.PedDeclarations.Add(new PedDeclaration { PolicyId = r("policy_id"), MemberId = r("member_id"), Code = r("code"), Description = r("description"), OnsetDate = D(r("onset_date")), DeclaredOn = D(r("declared_on")) });
        await Flush();

        foreach (var r in Rows(F("encounters.csv")))
            _db.Encounters.Add(new EncounterRow { Id = r("encounter_id"), MemberId = r("member_id"), ProviderId = r("provider_id"), EncounterClass = r("encounter_class"), Start = D(r("start")), Stop = D(r("stop")), ReasonCode = r("reason_code"), ReasonDescription = r("reason_description"), PackageCode = r("package_code"), LosDays = I(r("los_days")), CostInr = M(r("cost_inr")) });
        await Flush();
        foreach (var r in Rows(F("conditions.csv")))
            _db.Conditions.Add(new ConditionRow { MemberId = r("member_id"), Code = r("code"), Description = r("description"), Start = D(r("start")), Stop = DN(r("stop")), Chronic = B(r("chronic")) });
        foreach (var r in Rows(F("medications.csv")))
            _db.Medications.Add(new MedicationRow { MemberId = r("member_id"), Code = r("code"), Description = r("description"), Start = D(r("start")), Stop = D(r("stop")), CostInr = M(r("cost_inr")) });
        await Flush();
        foreach (var r in Rows(F("observations.csv")))
            _db.Observations.Add(new ObservationRow { MemberId = r("member_id"), Code = r("code"), Date = D(r("date")), Value = double.Parse(r("value"), CultureInfo.InvariantCulture) });
        await Flush();

        var items = Rows(F("claim_items.csv")).Select(r => new ClaimItem
        {
            ClaimId = r("claim_id"), LineNo = I(r("line_no")), Category = r("category"), Description = r("description"),
            Quantity = M(r("quantity")), UnitPrice = M(r("unit_price")), Amount = M(r("amount")),
        }).GroupBy(i => i.ClaimId).ToDictionary(g => g.Key, g => g.ToList());
        var n = 0;
        foreach (var r in Rows(F("claims.csv")))
        {
            var sub = D(r("submitted_at"));
            var c = new Claim
            {
                Id = r("claim_id"), ClaimNumber = r("claim_number"), MemberId = r("member_id"), PolicyId = r("policy_id"), ProviderId = r("provider_id"),
                ClaimType = r("claim_type"), AdmissionDate = D(r("admission_date")), DischargeDate = D(r("discharge_date")), SubmittedOn = sub,
                DiagnosisCode = r("diagnosis_code"), DiagnosisDescription = r("diagnosis_description"), PackageCode = r("package_code"),
                ProcedureCode = r("procedure_code"), IsAccident = B(r("is_accident")), RoomCategory = r("room_category"), LosDays = I(r("los_days")),
                ClaimedAmount = M(r("claimed_amount")), PackageBenchmark = M(r("package_benchmark")), DocumentsSubmitted = r("documents_submitted"),
                PriorConditions = r("prior_conditions"), State = ClaimState.Received, IdempotencyKey = "seed:" + r("claim_id"), Source = "SEED",
                CreatedAt = new DateTimeOffset(sub.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), UpdatedAt = DateTimeOffset.UtcNow,
                Items = items.GetValueOrDefault(r("claim_id")) ?? new List<ClaimItem>(),
            };
            _db.Claims.Add(c);
            _db.ClaimStateHistory.Add(new ClaimStateHistory { ClaimId = c.Id, FromState = null, ToState = ClaimState.Received, Actor = "seed", Reason = "Historical claim loaded", At = DateTimeOffset.UtcNow });
            if (++n % 500 == 0) await Flush();
        }
        await Flush();
        _db.ChangeTracker.AutoDetectChangesEnabled = true;
        await _audit.AppendAsync("seed", "SEED_LOADED", "Dataset", Path.GetFileName(dir), new { claims = n, members = await _db.Members.CountAsync() });
        _log.LogInformation("Seeded {Claims} claims", n);
    }
}
