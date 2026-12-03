using System.Globalization;
using Prism.Core.Policy;

namespace Prism.Core.Adjudication;

public sealed record ClaimLine(string Category, string Description, decimal Quantity, decimal UnitPrice, decimal Amount);

public sealed record PriorCondition(string Code, DateOnly OnsetDate);

public sealed record PolicySnapshot(string ProductCode, decimal SumInsured, DateOnly InceptionDate, DateOnly? LapseDate, int EntryAge);

public sealed record AdjudicationInput(
    PolicySnapshot Policy,
    IReadOnlyCollection<string> DeclaredPedCodes,
    DateOnly AdmissionDate,
    string PackageCode,
    string DiagnosisCode,
    bool IsAccident,
    IReadOnlyList<ClaimLine> Items,
    IReadOnlyList<PriorCondition> PriorConditions,
    decimal PaidInPolicyYear);

public static class Outcome
{
    public const string Pass = "PASS", Fail = "FAIL", Applied = "APPLIED", NotApplicable = "NOT_APPLICABLE", Flag = "FLAG", Skipped = "SKIPPED";
}

public static class Decisions
{
    public const string Approved = "APPROVED", PartiallyApproved = "PARTIALLY_APPROVED", Denied = "DENIED", Ineligible = "INELIGIBLE";
}

public sealed record RuleTraceEntry(
    int Step, string RuleId, string RuleName, string? ClauseId, string Outcome, string Detail,
    decimal? AmountBefore, decimal? AmountAfter, IReadOnlyDictionary<string, string> Inputs);

public sealed record LineResult(int LineNo, string Category, string Description, decimal Amount, decimal Admissible, string? Note);

public sealed record AdjudicationResult(
    string Decision, decimal ClaimedAmount, decimal AdmissibleAmount, decimal CopayAmount, decimal PayableAmount,
    bool RuleConflict, string? DenialClause, string? DenialReason, string RuleVersion,
    IReadOnlyList<RuleTraceEntry> Trace, IReadOnlyList<string> FiredRules, IReadOnlyList<LineResult> Lines)
{
    public bool IsDenied => Decision is Decisions.Denied or Decisions.Ineligible;
}

/// <summary>
/// Deterministic adjudication of Indian indemnity health claims. Every step writes a trace entry that cites
/// the policy clause it implements. Specification: ml-service/prism_ml/adjudication/oracle.py (docstring),
/// implemented independently there for the golden-set differential test.
/// </summary>
public sealed class AdjudicationEngine
{
    private static readonly HashSet<string> Proportional = new() { "ROOM_RENT", "NURSING", "PROFESSIONAL_FEES", "OT_CHARGES", "OTHER" };

    public static readonly IReadOnlyDictionary<string, string> ClauseTitles = new Dictionary<string, string>
    {
        ["2.1"] = "Policy in force on the date of admission",
        ["3.2"] = "Room rent and ICU limits",
        ["3.3"] = "Proportionate deduction",
        ["3.4"] = "Procedure sub-limits",
        ["4.1"] = "Initial waiting period",
        ["4.2"] = "Specific disease / procedure waiting period",
        ["4.3"] = "Pre-existing disease waiting period",
        ["4.4"] = "Moratorium and non-disclosure",
        ["5.1"] = "Permanent exclusions",
        ["6.2"] = "Non-payable items",
        ["7.1"] = "Co-payment",
        ["8.1"] = "Sum insured",
    };

    private readonly Catalog _catalog;

    public AdjudicationEngine(Catalog catalog) => _catalog = catalog;

    public static decimal R2(decimal x) => Math.Round(x, 2, MidpointRounding.AwayFromZero);

    /// <summary>Completed calendar months from start to end.</summary>
    public static int MonthsBetween(DateOnly start, DateOnly end)
    {
        var m = (end.Year - start.Year) * 12 + (end.Month - start.Month);
        if (end.Day < start.Day) m--;
        return m;
    }

    public static bool IsPolicyActive(PolicySnapshot p, DateOnly on) =>
        p.InceptionDate <= on && (p.LapseDate is null || on < p.LapseDate.Value);

    public AdjudicationResult Adjudicate(AdjudicationInput input)
    {
        var pol = input.Policy;
        var rules = _catalog.VersionFor(pol.ProductCode, input.AdmissionDate);
        var pkg = _catalog.Packages.TryGetValue(input.PackageCode, out var p) ? p
            : throw new KeyNotFoundException($"unknown package {input.PackageCode}");
        var claimed = R2(input.Items.Sum(i => i.Amount));
        var trace = new List<RuleTraceEntry>();
        var fired = new List<string>();
        var conflict = false;
        var step = 0;
        var lines = input.Items.Select((i, n) => new MutableLine(n + 1, i)).ToList();

        void T(string id, string name, string? clause, string outcome, string detail, decimal? before = null, decimal? after = null,
               params (string, object?)[] inputs) =>
            trace.Add(new RuleTraceEntry(++step, id, name, clause, outcome, detail, before, after,
                inputs.ToDictionary(x => x.Item1, x => Convert.ToString(x.Item2, CultureInfo.InvariantCulture) ?? "")));

        AdjudicationResult Deny(string ruleId, string clause, string decision, string reason)
        {
            fired.Add(ruleId);
            foreach (var (id, name) in Remaining(trace)) T(id, name, null, Outcome.Skipped, "Not evaluated: claim already denied");
            return new AdjudicationResult(decision, claimed, 0m, 0m, 0m, conflict, clause, reason, rules.Version, trace, fired,
                lines.Select(l => new LineResult(l.No, l.Line.Category, l.Line.Description, l.Line.Amount, 0m, null)).ToList());
        }

        // R01 eligibility
        var active = IsPolicyActive(pol, input.AdmissionDate);
        T("R01", "Eligibility", "2.1", active ? Outcome.Pass : Outcome.Fail,
            active ? "Policy in force on admission date" : "No active policy on the admission date",
            inputs: new[] { ("admissionDate", (object?)input.AdmissionDate.ToString("yyyy-MM-dd")), ("inceptionDate", pol.InceptionDate.ToString("yyyy-MM-dd")), ("lapseDate", pol.LapseDate?.ToString("yyyy-MM-dd")) });
        if (!active) return Deny("R01", "2.1", Decisions.Ineligible, "No active policy on the admission date (clause 2.1)");

        // R02 initial waiting
        var initialDays = rules.Int("INITIAL_WAITING_DAYS");
        var inInitial = input.AdmissionDate < pol.InceptionDate.AddDays(initialDays);
        if (inInitial && !input.IsAccident)
        {
            T("R02", "Initial waiting period", rules.Clause("INITIAL_WAITING_DAYS"), Outcome.Fail,
                $"Admission within {initialDays} days of inception and not an accident",
                inputs: new[] { ("daysSinceInception", (object?)(input.AdmissionDate.DayNumber - pol.InceptionDate.DayNumber)), ("isAccident", input.IsAccident) });
            return Deny("R02", rules.Clause("INITIAL_WAITING_DAYS"), Decisions.Denied, $"Initial {initialDays}-day waiting period (clause {rules.Clause("INITIAL_WAITING_DAYS")})");
        }
        T("R02", "Initial waiting period", rules.Clause("INITIAL_WAITING_DAYS"), Outcome.Pass,
            inInitial ? "Within initial waiting period but accident: exempt" : $"Beyond the {initialDays}-day initial waiting period",
            inputs: new[] { ("daysSinceInception", (object?)(input.AdmissionDate.DayNumber - pol.InceptionDate.DayNumber)), ("isAccident", input.IsAccident) });

        var months = MonthsBetween(pol.InceptionDate, input.AdmissionDate);

        // R03 specific disease waiting
        var specMonths = rules.Int("SPECIFIC_WAITING_MONTHS");
        if (pkg.SpecificDiseaseWaiting && months < specMonths)
        {
            T("R03", "Specific disease waiting period", rules.Clause("SPECIFIC_WAITING_MONTHS"), Outcome.Fail,
                $"{pkg.Description} is a listed procedure; {months} of {specMonths} months completed",
                inputs: new[] { ("monthsSinceInception", (object?)months), ("package", pkg.Code) });
            return Deny("R03", rules.Clause("SPECIFIC_WAITING_MONTHS"), Decisions.Denied, $"{specMonths}-month specific disease waiting period (clause {rules.Clause("SPECIFIC_WAITING_MONTHS")})");
        }
        T("R03", "Specific disease waiting period", rules.Clause("SPECIFIC_WAITING_MONTHS"),
            pkg.SpecificDiseaseWaiting ? Outcome.Pass : Outcome.NotApplicable,
            pkg.SpecificDiseaseWaiting ? $"{months} months completed (>= {specMonths})" : "Package not subject to specific waiting",
            inputs: new[] { ("monthsSinceInception", (object?)months), ("package", pkg.Code) });

        // R04 PED waiting
        var related = _catalog.RelatedConditions(input.DiagnosisCode).ToHashSet();
        var declared = input.DeclaredPedCodes.ToHashSet();
        var pedMonths = rules.Int("PED_WAITING_MONTHS");
        var declaredRelated = related.Intersect(declared).OrderBy(x => x).ToList();
        if (declaredRelated.Count > 0 && months < pedMonths)
        {
            T("R04", "Pre-existing disease waiting period", rules.Clause("PED_WAITING_MONTHS"), Outcome.Fail,
                $"Declared PED {string.Join(", ", declaredRelated)} related to diagnosis; {months} of {pedMonths} months completed",
                inputs: new[] { ("monthsSinceInception", (object?)months), ("pedWaitingMonths", pedMonths), ("ruleVersion", rules.Version) });
            return Deny("R04", rules.Clause("PED_WAITING_MONTHS"), Decisions.Denied, $"{pedMonths}-month pre-existing disease waiting period (clause {rules.Clause("PED_WAITING_MONTHS")})");
        }
        T("R04", "Pre-existing disease waiting period", rules.Clause("PED_WAITING_MONTHS"),
            declaredRelated.Count > 0 ? Outcome.Pass : Outcome.NotApplicable,
            declaredRelated.Count > 0 ? $"Declared related PED; waiting of {pedMonths} months completed ({months})" : "No declared PED related to the diagnosis",
            inputs: new[] { ("monthsSinceInception", (object?)months), ("pedWaitingMonths", pedMonths), ("ruleVersion", rules.Version) });

        // R05 non-disclosure / moratorium
        var undisclosed = input.PriorConditions
            .Where(c => related.Contains(c.Code) && !declared.Contains(c.Code) && c.OnsetDate < pol.InceptionDate)
            .Select(c => c.Code).Distinct().OrderBy(x => x).ToList();
        var moratorium = rules.Int("MORATORIUM_MONTHS");
        if (undisclosed.Count == 0)
            T("R05", "Moratorium / non-disclosure", rules.Clause("MORATORIUM_MONTHS"), Outcome.NotApplicable, "No undisclosed related condition before inception");
        else if (months >= moratorium)
        {
            fired.Add("R05-MORATORIUM");
            T("R05", "Moratorium / non-disclosure", rules.Clause("MORATORIUM_MONTHS"), Outcome.Pass,
                $"Undisclosed {string.Join(", ", undisclosed)} but {months} months of continuous cover >= moratorium {moratorium}: claim cannot be contested on non-disclosure",
                inputs: new[] { ("monthsSinceInception", (object?)months), ("moratoriumMonths", moratorium) });
        }
        else
        {
            fired.Add("R05-CONFLICT");
            conflict = true;
            T("R05", "Moratorium / non-disclosure", rules.Clause("MORATORIUM_MONTHS"), Outcome.Flag,
                $"Undisclosed related condition(s) {string.Join(", ", undisclosed)} with onset before inception; inside moratorium ({months} < {moratorium}). Rule conflict: senior review required",
                inputs: new[] { ("monthsSinceInception", (object?)months), ("moratoriumMonths", moratorium) });
        }

        // R06 exclusions
        var excluded = rules.List("EXCLUDED_PACKAGES").Contains(pkg.Code);
        T("R06", "Permanent exclusions", rules.Clause("EXCLUDED_PACKAGES"), excluded ? Outcome.Fail : Outcome.Pass,
            excluded ? $"{pkg.Description} is excluded under this product" : "Treatment not excluded");
        if (excluded) return Deny("R06", rules.Clause("EXCLUDED_PACKAGES"), Decisions.Denied, $"Excluded treatment: {pkg.Description} (clause {rules.Clause("EXCLUDED_PACKAGES")})");

        // R07 non-payables
        var before = Sum(lines);
        if (!rules.Bool("CONSUMABLES_COVERED"))
        {
            foreach (var l in lines.Where(l => l.Line.Category == "CONSUMABLES" && l.Admissible > 0))
            {
                l.Admissible = 0m;
                l.Note = "Non-payable consumable";
                if (!fired.Contains("R07")) fired.Add("R07");
            }
        }
        T("R07", "Non-payable items", rules.Clause("CONSUMABLES_COVERED"), fired.Contains("R07") ? Outcome.Applied : Outcome.NotApplicable,
            rules.Bool("CONSUMABLES_COVERED") ? "Consumables covered by this product" : "Consumables are non-payable under this product",
            before, Sum(lines));

        // R08 room rent / ICU
        before = Sum(lines);
        var capPct = rules.Dec("ROOM_RENT_CAP_PCT");
        var roomApplied = false;
        if (capPct > 0)
        {
            var cap = pol.SumInsured * capPct / 100m;
            var room = lines.FirstOrDefault(l => l.Line.Category == "ROOM_RENT");
            if (room is not null && room.Line.UnitPrice > cap)
            {
                roomApplied = true;
                fired.Add("R08-ROOM");
                var proportionate = rules.Bool("PROPORTIONATE_DEDUCTION");
                foreach (var l in lines)
                {
                    if (l.Line.Category == "ROOM_RENT")
                    {
                        l.Admissible = R2(cap * l.Line.Quantity);
                        l.Note = $"Capped at {cap:0.##}/day";
                    }
                    else if (Proportional.Contains(l.Line.Category) && proportionate)
                    {
                        l.Admissible = R2(l.Admissible * cap / room.Line.UnitPrice);
                        l.Note = $"Proportionate deduction x {cap:0.##}/{room.Line.UnitPrice:0.##}";
                    }
                }
                T("R08-ROOM", "Room rent cap and proportionate deduction", rules.Clause("ROOM_RENT_CAP_PCT"), Outcome.Applied,
                    $"Room rate {room.Line.UnitPrice:0.##}/day above cap {cap:0.##}/day ({capPct}% of sum insured)" +
                    (proportionate ? $"; associated charges reduced in proportion (clause {rules.Clause("PROPORTIONATE_DEDUCTION")}); pharmacy, implants, diagnostics, ICU exempt" : ""),
                    before, Sum(lines), ("capPerDay", cap), ("roomRate", room.Line.UnitPrice), ("ratio", Math.Round(cap / room.Line.UnitPrice, 6)));
            }
        }
        if (!roomApplied)
            T("R08-ROOM", "Room rent cap and proportionate deduction", rules.Clause("ROOM_RENT_CAP_PCT"), Outcome.NotApplicable,
                capPct > 0 ? "Room rate within cap" : "No room rent cap on this product");

        before = Sum(lines);
        var icuPct = rules.Dec("ICU_CAP_PCT");
        var icuApplied = false;
        if (icuPct > 0)
        {
            var icuCap = pol.SumInsured * icuPct / 100m;
            foreach (var l in lines.Where(l => l.Line.Category == "ICU" && l.Line.UnitPrice > icuCap))
            {
                l.Admissible = R2(icuCap * l.Line.Quantity);
                l.Note = $"ICU capped at {icuCap:0.##}/day";
                icuApplied = true;
            }
            if (icuApplied)
            {
                fired.Add("R08-ICU");
                T("R08-ICU", "ICU cap", rules.Clause("ICU_CAP_PCT"), Outcome.Applied, $"ICU rate above cap {icuCap:0.##}/day ({icuPct}% of sum insured)", before, Sum(lines));
            }
        }
        if (!icuApplied) T("R08-ICU", "ICU cap", rules.Clause("ICU_CAP_PCT"), Outcome.NotApplicable, icuPct > 0 ? "ICU charges within cap or none" : "No ICU cap on this product");

        // R09 sub-limit
        var admissible = R2(Sum(lines));
        var subKey = $"SUBLIMIT:{pkg.Code}";
        if (rules.Has(subKey) && admissible > rules.Dec(subKey))
        {
            var b = admissible;
            admissible = rules.Dec(subKey);
            fired.Add("R09");
            T("R09", "Sub-limit", rules.Clause(subKey), Outcome.Applied, $"{pkg.Description} limited to {admissible:0.00}", b, admissible);
        }
        else
            T("R09", "Sub-limit", rules.Has(subKey) ? rules.Clause(subKey) : "3.4", rules.Has(subKey) ? Outcome.Pass : Outcome.NotApplicable,
                rules.Has(subKey) ? $"Within sub-limit {rules.Dec(subKey):0.00}" : "No sub-limit for this package", admissible, admissible);

        // R10 co-pay
        var copayKey = pol.EntryAge >= 61 ? "COPAY_PCT_ENTRY_AGE_61" : "COPAY_PCT";
        var pct = rules.Dec(copayKey);
        var copay = R2(admissible * pct / 100m);
        if (copay > 0) fired.Add("R10");
        var payable = admissible - copay;
        T("R10", "Co-payment", rules.Clause(copayKey), copay > 0 ? Outcome.Applied : Outcome.NotApplicable,
            copay > 0 ? $"{pct}% co-pay (entry age {pol.EntryAge})" : "No co-pay applies", admissible, payable, ("copayPct", pct), ("entryAge", pol.EntryAge));

        // R11 sum insured balance
        var balance = Math.Max(pol.SumInsured - input.PaidInPolicyYear, 0m);
        if (payable > balance)
        {
            var b = payable;
            payable = R2(balance);
            fired.Add("R11");
            T("R11", "Sum insured balance", "8.1", Outcome.Applied, $"Limited to remaining sum insured {balance:0.00} for this policy year", b, payable,
                ("sumInsured", pol.SumInsured), ("paidInPolicyYear", input.PaidInPolicyYear));
        }
        else
            T("R11", "Sum insured balance", "8.1", Outcome.Pass, $"Within remaining sum insured {balance:0.00}", payable, payable,
                ("sumInsured", pol.SumInsured), ("paidInPolicyYear", input.PaidInPolicyYear));

        payable = R2(payable);
        string decision;
        string? clauseOut = null, reason = null;
        if (payable <= 0) { decision = Decisions.Denied; clauseOut = "8.1"; reason = "Sum insured exhausted for this policy year (clause 8.1)"; }
        else if (payable == claimed) decision = Decisions.Approved;
        else decision = Decisions.PartiallyApproved;

        return new AdjudicationResult(decision, claimed, admissible, copay, payable, conflict, clauseOut, reason, rules.Version, trace, fired,
            lines.Select(l => new LineResult(l.No, l.Line.Category, l.Line.Description, l.Line.Amount, l.Admissible, l.Note)).ToList());
    }

    private static readonly (string Id, string Name)[] AllSteps =
    {
        ("R01", "Eligibility"), ("R02", "Initial waiting period"), ("R03", "Specific disease waiting period"),
        ("R04", "Pre-existing disease waiting period"), ("R05", "Moratorium / non-disclosure"), ("R06", "Permanent exclusions"),
        ("R07", "Non-payable items"), ("R08-ROOM", "Room rent cap and proportionate deduction"), ("R08-ICU", "ICU cap"),
        ("R09", "Sub-limit"), ("R10", "Co-payment"), ("R11", "Sum insured balance"),
    };

    private static IEnumerable<(string, string)> Remaining(List<RuleTraceEntry> done)
    {
        var seen = done.Select(t => t.RuleId).ToHashSet();
        return AllSteps.Where(s => !seen.Contains(s.Id)).Select(s => (s.Id, s.Name)).ToList();
    }

    private static decimal Sum(List<MutableLine> lines) => lines.Sum(l => l.Admissible);

    private sealed class MutableLine
    {
        public MutableLine(int no, ClaimLine line) { No = no; Line = line; Admissible = line.Amount; }
        public int No { get; }
        public ClaimLine Line { get; }
        public decimal Admissible { get; set; }
        public string? Note { get; set; }
    }
}
