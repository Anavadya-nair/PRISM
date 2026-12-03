using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Prism.Core.Policy;

/// <summary>One rule row of a policy version: key, value and the policy-wording clause it implements.</summary>
public sealed record PolicyRule(string Key, string Value, string Clause);

/// <summary>A versioned rule set for one product. A claim is adjudicated against the version in force on the admission date.</summary>
public sealed class RuleSet
{
    private readonly Dictionary<string, PolicyRule> _rules;

    public RuleSet(string productCode, string version, DateOnly effectiveFrom, IEnumerable<PolicyRule> rules)
    {
        ProductCode = productCode;
        Version = version;
        EffectiveFrom = effectiveFrom;
        _rules = rules.ToDictionary(r => r.Key, StringComparer.Ordinal);
    }

    public string ProductCode { get; }
    public string Version { get; }
    public DateOnly EffectiveFrom { get; }
    public IReadOnlyCollection<PolicyRule> Rules => _rules.Values;

    public bool Has(string key) => _rules.ContainsKey(key);
    public PolicyRule Rule(string key) => _rules.TryGetValue(key, out var r) ? r : throw new KeyNotFoundException($"{Version}: rule {key} missing");
    public string Text(string key) => Rule(key).Value;
    public int Int(string key) => int.Parse(Rule(key).Value, CultureInfo.InvariantCulture);
    public decimal Dec(string key) => decimal.Parse(Rule(key).Value, CultureInfo.InvariantCulture);
    public bool Bool(string key) => string.Equals(Rule(key).Value, "true", StringComparison.OrdinalIgnoreCase);
    public string Clause(string key) => Rule(key).Clause;
    public IReadOnlyList<string> List(string key) => Text(key).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed record PackageRate(
    string Code, string Description, string Specialty, string Kind, decimal BaseRateInr, int TypicalLos, int IcuDays,
    decimal ImplantInr, bool IsAccident, string ProcedureCode, IReadOnlyList<string> AllowedDiagnoses, bool SpecificDiseaseWaiting)
{
    public bool AllowsDiagnosis(string dx) => AllowedDiagnoses.Contains("*") || AllowedDiagnoses.Contains(dx);
}

/// <summary>Products, rule versions, packages, required documents and the PED-related map.</summary>
public sealed class Catalog
{
    public static readonly IReadOnlyDictionary<int, decimal> TierMultiplier = new Dictionary<int, decimal> { [1] = 1.30m, [2] = 1.00m, [3] = 0.80m };
    public const decimal GeneralWardRate = 1500m;
    public const decimal NursingPerDay = 400m;

    public Catalog(IEnumerable<RuleSet> versions, IEnumerable<PackageRate> packages,
                   IReadOnlyDictionary<string, IReadOnlyList<string>> requiredDocuments,
                   IReadOnlyDictionary<string, IReadOnlyList<string>> pedRelated,
                   IReadOnlyDictionary<string, string> productNames)
    {
        Versions = versions.OrderBy(v => v.EffectiveFrom).ToList();
        Packages = packages.ToDictionary(p => p.Code);
        RequiredDocuments = requiredDocuments;
        PedRelated = pedRelated;
        ProductNames = productNames;
    }

    public IReadOnlyList<RuleSet> Versions { get; }
    public IReadOnlyDictionary<string, PackageRate> Packages { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> RequiredDocuments { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> PedRelated { get; }
    public IReadOnlyDictionary<string, string> ProductNames { get; }

    public RuleSet VersionFor(string productCode, DateOnly on)
    {
        var candidates = Versions.Where(v => v.ProductCode == productCode).ToList();
        if (candidates.Count == 0) throw new KeyNotFoundException($"unknown product {productCode}");
        return candidates.LastOrDefault(v => v.EffectiveFrom <= on) ?? candidates[0];
    }

    public IReadOnlyList<string> RelatedConditions(string diagnosisCode) =>
        PedRelated.TryGetValue(diagnosisCode, out var l) ? l : Array.Empty<string>();

    /// <summary>Expected bill at the package rate in a general ward (same formula as the Python claims layer).</summary>
    public decimal PackageBenchmark(string packageCode, int tier)
    {
        var p = Packages[packageCode];
        var mult = TierMultiplier.GetValueOrDefault(tier, 1.0m);
        var los = p.Kind == "DayCare" ? 0 : p.TypicalLos;
        return Math.Round(p.BaseRateInr * mult + los * (GeneralWardRate * mult + NursingPerDay) + p.ImplantInr, 2, MidpointRounding.AwayFromZero);
    }

    // ---------------- loading from the shared reference files ----------------

    private sealed class ProductsFile
    {
        [JsonPropertyName("products")] public List<ProductDto> Products { get; set; } = new();
        [JsonPropertyName("requiredDocuments")] public Dictionary<string, List<string>> RequiredDocuments { get; set; } = new();
        [JsonPropertyName("pedRelated")] public Dictionary<string, List<string>> PedRelated { get; set; } = new();
    }

    public sealed class ProductDto
    {
        [JsonPropertyName("productCode")] public string ProductCode { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("sumInsuredOptions")] public List<decimal> SumInsuredOptions { get; set; } = new();
        [JsonPropertyName("versions")] public List<VersionDto> Versions { get; set; } = new();
    }

    public sealed class VersionDto
    {
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("effectiveFrom")] public string EffectiveFrom { get; set; } = "";
        [JsonPropertyName("rules")] public List<RuleDto> Rules { get; set; } = new();
    }

    public sealed class RuleDto
    {
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("value")] public string Value { get; set; } = "";
        [JsonPropertyName("clause")] public string Clause { get; set; } = "";
    }

    public static IReadOnlyList<ProductDto> ReadProducts(string productsJsonPath) =>
        JsonSerializer.Deserialize<ProductsFile>(File.ReadAllText(productsJsonPath))!.Products;

    public static IReadOnlyList<PackageRate> ReadPackages(string csvPath)
    {
        var lines = File.ReadAllLines(csvPath);
        var header = lines[0].Split(',');
        int Col(string n) => Array.IndexOf(header, n);
        var list = new List<PackageRate>();
        foreach (var line in lines.Skip(1).Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var f = line.Split(',');
            list.Add(new PackageRate(
                f[Col("package_code")], f[Col("description")], f[Col("specialty")], f[Col("kind")],
                decimal.Parse(f[Col("base_rate_inr")], CultureInfo.InvariantCulture), int.Parse(f[Col("typical_los")]),
                int.Parse(f[Col("icu_days")]), decimal.Parse(f[Col("implant_inr")], CultureInfo.InvariantCulture),
                f[Col("is_accident")] == "1", f[Col("procedure_code")], f[Col("allowed_diagnoses")].Split(';'),
                f[Col("specific_disease_waiting")] == "1"));
        }
        return list;
    }

    public static Catalog Load(string referenceDir)
    {
        var file = JsonSerializer.Deserialize<ProductsFile>(File.ReadAllText(Path.Combine(referenceDir, "policy_products.json")))!;
        var versions = file.Products.SelectMany(p => p.Versions.Select(v => new RuleSet(
            p.ProductCode, v.Version, DateOnly.Parse(v.EffectiveFrom, CultureInfo.InvariantCulture),
            v.Rules.Select(r => new PolicyRule(r.Key, r.Value, r.Clause)))));
        return new Catalog(
            versions,
            ReadPackages(Path.Combine(referenceDir, "package_rates.csv")),
            file.RequiredDocuments.ToDictionary(k => k.Key, v => (IReadOnlyList<string>)v.Value),
            file.PedRelated.ToDictionary(k => k.Key, v => (IReadOnlyList<string>)v.Value),
            file.Products.ToDictionary(p => p.ProductCode, p => p.Name));
    }
}
