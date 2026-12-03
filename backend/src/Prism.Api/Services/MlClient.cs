using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Prism.Api.Services;

/// <summary>Typed client for the stateless Python scoring service. Contract: ml-service/prism_ml/api/schemas.py (v1).</summary>
public class MlClient
{
    public static readonly JsonSerializerOptions Snake = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly HttpClient _http;
    public MlClient(HttpClient http) => _http = http;

    public async Task<MlHealth?> HealthAsync(CancellationToken ct = default)
    {
        try { return await _http.GetFromJsonAsync<MlHealth>("/health", Snake, ct); }
        catch (Exception) { return null; }
    }

    public async Task<JsonElement?> ModelsAsync(CancellationToken ct = default)
    {
        try { return await _http.GetFromJsonAsync<JsonElement>("/v1/models", Snake, ct); }
        catch (Exception) { return null; }
    }

    public async Task<FraudScoreResponse> ScoreFraudAsync(FraudScoreRequest req, CancellationToken ct = default)
    {
        var res = await _http.PostAsJsonAsync("/v1/fraud/score", req, Snake, ct);
        if (!res.IsSuccessStatusCode) throw new MlServiceException($"fraud scoring failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync(ct)}");
        return (await res.Content.ReadFromJsonAsync<FraudScoreResponse>(Snake, ct))!;
    }

    public async Task<List<RiskScoreResponse>> ScoreRiskBatchAsync(List<RiskScoreRequest> items, CancellationToken ct = default)
    {
        var res = await _http.PostAsJsonAsync("/v1/risk/score-batch", new { items }, Snake, ct);
        if (!res.IsSuccessStatusCode) throw new MlServiceException($"risk scoring failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync(ct)}");
        return (await res.Content.ReadFromJsonAsync<RiskBatchResponse>(Snake, ct))!.Results;
    }
}

public class MlServiceException(string message) : Exception(message);

public record MlHealth(string Status, string? RiskModel, string? FraudModel);

// ---- fraud contract (claim-side only: no member risk field exists here) ----
public record FraudClaimItem(string Category, decimal Amount);
public record FraudClaim(string ClaimId, string ClaimType, DateOnly AdmissionDate, DateOnly DischargeDate, DateOnly SubmittedAt,
    string PackageCode, string DiagnosisCode, int LosDays, decimal ClaimedAmount, decimal PackageBenchmark, int DaysSinceInception,
    List<FraudClaimItem> Items);
public record ProviderContext(string ProviderId, string Specialty, int Tier,
    [property: JsonPropertyName("claims_30d")] int Claims30d,
    [property: JsonPropertyName("mean_amount_30d")] decimal MeanAmount30d,
    [property: JsonPropertyName("high_value_share_30d")] double HighValueShare30d);
public record ClaimContext(int ExactDupCount, int NearDupCount,
    [property: JsonPropertyName("member_claims_90d")] int MemberClaims90d, ProviderContext Provider);
public record FraudScoreRequest(FraudClaim Claim, ClaimContext Context);
public record TriggeredRule(string RuleId, string Description, double Weight, bool Hard);
public record FraudFactor(string Feature, string Label, double Value, double Contribution);
public record FraudScoreResponse(string ClaimId, string ModelVersion, double AnomalyPercentile, double AnomalyStrength, double RuleScore,
    double CombinedScore, double RecommendedThreshold, bool HardRuleTriggered, List<TriggeredRule> TriggeredRules, List<FraudFactor> TopFeatures);

// ---- risk contract ----
public record RiskMember(string MemberId, DateOnly BirthDate, string Gender);
public record RiskEncounter(string EncounterClass, DateOnly Start, DateOnly Stop, decimal CostInr);
public record RiskCondition(string Code, DateOnly Start, bool Chronic);
public record RiskObservation(string Code, DateOnly Date, double Value);
public record RiskMedication(string Code, DateOnly Start, DateOnly Stop, decimal CostInr);
public record RiskHistory(List<RiskEncounter> Encounters, List<RiskCondition> Conditions, List<RiskObservation> Observations, List<RiskMedication> Medications);
public record RiskScoreRequest(RiskMember Member, DateOnly IndexDate, RiskHistory History);
public record RiskFactor(string Feature, string Label, double? Value, double Shap, string Direction);
public record RiskScoreResponse(string MemberId, string ModelVersion, DateOnly IndexDate, double Probability, double RawScore, string Band,
    List<RiskFactor> TopFactors, string ExplanationSpace, string FeatureSnapshotHash, Dictionary<string, double?> Features);
public record RiskBatchResponse(List<RiskScoreResponse> Results);
