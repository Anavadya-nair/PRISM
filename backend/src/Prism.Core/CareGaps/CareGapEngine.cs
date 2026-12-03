using System.Text.Json;
using System.Text.Json.Serialization;

namespace Prism.Core.CareGaps;

public sealed class CareGapRule
{
    [JsonPropertyName("ruleId")] public string RuleId { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("conditionCodes")] public List<string> ConditionCodes { get; set; } = new();
    [JsonPropertyName("conditionName")] public string ConditionName { get; set; } = "";
    [JsonPropertyName("testCode")] public string TestCode { get; set; } = "";
    [JsonPropertyName("testName")] public string TestName { get; set; } = "";
    [JsonPropertyName("intervalMonths")] public int IntervalMonths { get; set; }
    [JsonPropertyName("source")] public string Source { get; set; } = "";
}

public sealed class CareGapRuleSet
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("rules")] public List<CareGapRule> Rules { get; set; } = new();

    public static CareGapRuleSet Load(string path) => JsonSerializer.Deserialize<CareGapRuleSet>(File.ReadAllText(path))!;
}

public sealed record MemberCondition(string Code, DateOnly Onset);
public sealed record MemberObservation(string Code, DateOnly Date);

public sealed record CareGapFinding(
    string RuleId, string Name, string ConditionName, string TestName, DateOnly? LastTestDate, DateOnly DueDate,
    double MonthsOverdue, string Source, string RuleSetVersion);

/// <summary>
/// Guideline rules, not ML: a gap is open when a member has the condition and the monitoring test was not done
/// within the rule's interval. The engine only flags missing monitoring; it never recommends treatment.
/// </summary>
public sealed class CareGapEngine
{
    private readonly CareGapRuleSet _rules;

    public CareGapEngine(CareGapRuleSet rules) => _rules = rules;

    public string Version => _rules.Version;
    public IReadOnlyList<CareGapRule> Rules => _rules.Rules;

    public IReadOnlyList<CareGapFinding> Evaluate(IEnumerable<MemberCondition> conditions, IEnumerable<MemberObservation> observations, DateOnly asOf)
    {
        var cond = conditions.Where(c => c.Onset <= asOf).ToList();
        var obs = observations.Where(o => o.Date <= asOf).ToList();
        var gaps = new List<CareGapFinding>();
        foreach (var rule in _rules.Rules)
        {
            var match = cond.Where(c => rule.ConditionCodes.Contains(c.Code)).OrderBy(c => c.Onset).FirstOrDefault();
            if (match is null) continue;
            var last = obs.Where(o => o.Code == rule.TestCode).Select(o => (DateOnly?)o.Date).Max();
            // If never tested, the clock starts at diagnosis.
            var anchor = last ?? match.Onset;
            var due = anchor.AddMonths(rule.IntervalMonths);
            if (due >= asOf) continue;
            var overdue = Math.Round((asOf.DayNumber - due.DayNumber) / 30.44, 1);
            gaps.Add(new CareGapFinding(rule.RuleId, rule.Name, rule.ConditionName, rule.TestName, last, due, overdue, rule.Source, _rules.Version));
        }
        return gaps;
    }

    /// <summary>Outreach priority = open gaps x calibrated risk probability (higher first).</summary>
    public static double Priority(int openGaps, double calibratedRisk) => Math.Round(openGaps * calibratedRisk, 4);
}
