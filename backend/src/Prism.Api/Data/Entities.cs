using Microsoft.AspNetCore.Identity;
using Prism.Core.Workflow;

namespace Prism.Api.Data;

// ---------------- identity ----------------
public class AppUser : IdentityUser
{
    public string FullName { get; set; } = "";
    /// <summary>Set for Policyholder accounts: the member whose records this user may see.</summary>
    public string? MemberId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class RefreshToken
{
    public long Id { get; set; }
    public string UserId { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? ReplacedByHash { get; set; }
}

// ---------------- members & policy ----------------
public class Member
{
    public string Id { get; set; } = "";
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string Gender { get; set; } = "";
    public DateOnly BirthDate { get; set; }
    public string City { get; set; } = "";
    public string State { get; set; } = "";
    public int Tier { get; set; }
    public string FullName => $"{FirstName} {LastName}";
}

public class Provider
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string City { get; set; } = "";
    public string State { get; set; } = "";
    public int Tier { get; set; }
    public string Specialty { get; set; } = "";
    public bool Network { get; set; }
}

public class PolicyVersion
{
    public int Id { get; set; }
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string Version { get; set; } = "";
    public DateOnly EffectiveFrom { get; set; }
    public List<PolicyRuleRow> Rules { get; set; } = new();
}

/// <summary>Policy terms as configuration rows (sum-insured caps, co-pay, sub-limits, waiting periods...).</summary>
public class PolicyRuleRow
{
    public int Id { get; set; }
    public int PolicyVersionId { get; set; }
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public string Clause { get; set; } = "";
}

public class PackageRateRow
{
    public string Code { get; set; } = "";
    public string Description { get; set; } = "";
    public string Specialty { get; set; } = "";
    public string Kind { get; set; } = "";
    public decimal BaseRateInr { get; set; }
    public int TypicalLos { get; set; }
    public int IcuDays { get; set; }
    public decimal ImplantInr { get; set; }
    public bool IsAccident { get; set; }
    public string ProcedureCode { get; set; } = "";
    public string AllowedDiagnoses { get; set; } = "";
    public bool SpecificDiseaseWaiting { get; set; }
}

public class Policy
{
    public string Id { get; set; } = "";
    public string PolicyNumber { get; set; } = "";
    public string MemberId { get; set; } = "";
    public Member? Member { get; set; }
    public string ProductCode { get; set; } = "";
    public decimal SumInsured { get; set; }
    public DateOnly InceptionDate { get; set; }
    public DateOnly? LapseDate { get; set; }
    public int EntryAge { get; set; }
}

public class PedDeclaration
{
    public int Id { get; set; }
    public string PolicyId { get; set; } = "";
    public string MemberId { get; set; } = "";
    public string Code { get; set; } = "";
    public string Description { get; set; } = "";
    public DateOnly OnsetDate { get; set; }
    public DateOnly DeclaredOn { get; set; }
}

public class Consent
{
    public int Id { get; set; }
    public string MemberId { get; set; } = "";
    /// <summary>CLAIMS_PROCESSING or PREVENTIVE_OUTREACH (DPDP Act purpose limitation).</summary>
    public string Purpose { get; set; } = "";
    public bool Granted { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public string Source { get; set; } = "";
}

// ---------------- clinical history ----------------
public class ConditionRow
{
    public long Id { get; set; }
    public string MemberId { get; set; } = "";
    public string Code { get; set; } = "";
    public string Description { get; set; } = "";
    public DateOnly Start { get; set; }
    public DateOnly? Stop { get; set; }
    public bool Chronic { get; set; }
}

public class EncounterRow
{
    public string Id { get; set; } = "";
    public string MemberId { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string EncounterClass { get; set; } = "";
    public DateOnly Start { get; set; }
    public DateOnly Stop { get; set; }
    public string ReasonCode { get; set; } = "";
    public string ReasonDescription { get; set; } = "";
    public string PackageCode { get; set; } = "";
    public int LosDays { get; set; }
    public decimal CostInr { get; set; }
}

public class ObservationRow
{
    public long Id { get; set; }
    public string MemberId { get; set; } = "";
    public string Code { get; set; } = "";
    public DateOnly Date { get; set; }
    public double Value { get; set; }
}

public class MedicationRow
{
    public long Id { get; set; }
    public string MemberId { get; set; } = "";
    public string Code { get; set; } = "";
    public string Description { get; set; } = "";
    public DateOnly Start { get; set; }
    public DateOnly Stop { get; set; }
    public decimal CostInr { get; set; }
}

// ---------------- claims ----------------
public class Claim
{
    public string Id { get; set; } = "";
    public string ClaimNumber { get; set; } = "";
    public string MemberId { get; set; } = "";
    public Member? Member { get; set; }
    public string PolicyId { get; set; } = "";
    public Policy? Policy { get; set; }
    public string ProviderId { get; set; } = "";
    public Provider? Provider { get; set; }
    public string ClaimType { get; set; } = "";
    public DateOnly AdmissionDate { get; set; }
    public DateOnly DischargeDate { get; set; }
    public DateOnly SubmittedOn { get; set; }
    public string DiagnosisCode { get; set; } = "";
    public string DiagnosisDescription { get; set; } = "";
    public string PackageCode { get; set; } = "";
    public string ProcedureCode { get; set; } = "";
    public bool IsAccident { get; set; }
    public string RoomCategory { get; set; } = "";
    public int LosDays { get; set; }
    public decimal ClaimedAmount { get; set; }
    public decimal PackageBenchmark { get; set; }
    /// <summary>Semicolon-separated document types received (the files themselves are in DOCUMENTS).</summary>
    public string DocumentsSubmitted { get; set; } = "";
    /// <summary>Medical history recorded in the discharge summary: "code:yyyy-mm-dd;..." (a claim fact).</summary>
    public string PriorConditions { get; set; } = "";
    public ClaimState State { get; set; } = ClaimState.Received;
    public string IdempotencyKey { get; set; } = "";
    /// <summary>SEED (historical demo data), PORTAL (policyholder) or INTAKE (hospital / TPA via staff).</summary>
    public string Source { get; set; } = "PORTAL";
    public int ScoringAttempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public decimal? FinalPayableAmount { get; set; }
    public List<ClaimItem> Items { get; set; } = new();
}

public class ClaimItem
{
    public long Id { get; set; }
    public string ClaimId { get; set; } = "";
    public int LineNo { get; set; }
    public string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Amount { get; set; }
}

public class ClaimStateHistory
{
    public long Id { get; set; }
    public string ClaimId { get; set; } = "";
    public ClaimState? FromState { get; set; }
    public ClaimState ToState { get; set; }
    public string Actor { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

/// <summary>Output of the rule engine, stored separately from the claim.</summary>
public class AdjudicationResultRow
{
    public long Id { get; set; }
    public string ClaimId { get; set; } = "";
    public string RuleVersion { get; set; } = "";
    public string Decision { get; set; } = "";
    public decimal ClaimedAmount { get; set; }
    public decimal AdmissibleAmount { get; set; }
    public decimal CopayAmount { get; set; }
    public decimal PayableAmount { get; set; }
    public bool RuleConflict { get; set; }
    public string? DenialClause { get; set; }
    public string? DenialReason { get; set; }
    public string LinesJson { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; }
    public List<RuleTraceRow> Trace { get; set; } = new();
}

public class RuleTraceRow
{
    public long Id { get; set; }
    public long AdjudicationResultId { get; set; }
    public int Step { get; set; }
    public string RuleId { get; set; } = "";
    public string RuleName { get; set; } = "";
    public string? ClauseId { get; set; }
    public string Outcome { get; set; } = "";
    public string Detail { get; set; } = "";
    public decimal? AmountBefore { get; set; }
    public decimal? AmountAfter { get; set; }
    public string InputsJson { get; set; } = "{}";
}

public class FraudScoreRow
{
    public long Id { get; set; }
    public string ClaimId { get; set; } = "";
    public string ModelVersion { get; set; } = "";
    public double AnomalyPercentile { get; set; }
    public double RuleScore { get; set; }
    public double CombinedScore { get; set; }
    public double ThresholdInForce { get; set; }
    public bool HardRule { get; set; }
    public string TriggeredRulesJson { get; set; } = "[]";
    public string TopFeaturesJson { get; set; } = "[]";
    public string ContextJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The final decision on a claim, by the system (documented rule) or by a named human.</summary>
public class ClaimDecision
{
    public long Id { get; set; }
    public string ClaimId { get; set; } = "";
    public string Decision { get; set; } = "";
    public decimal PayableAmount { get; set; }
    public string DecidedBy { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? ClauseId { get; set; }
    public bool Automated { get; set; }
    public bool OverridesEngine { get; set; }
    public DateTimeOffset DecidedAt { get; set; }
}

public class ClaimDocument
{
    public long Id { get; set; }
    public string ClaimId { get; set; } = "";
    public string DocType { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long SizeBytes { get; set; }
    public string StoragePath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string UploadedBy { get; set; } = "";
    public DateTimeOffset UploadedAt { get; set; }
}

// ---------------- AI outputs ----------------
public class ModelVersionRow
{
    public int Id { get; set; }
    public string Kind { get; set; } = "";
    public string Version { get; set; } = "";
    public string MetadataJson { get; set; } = "{}";
    public DateTimeOffset FirstSeenAt { get; set; }
}

public class RiskAssessment
{
    public long Id { get; set; }
    public string MemberId { get; set; } = "";
    public string ModelVersion { get; set; } = "";
    public DateOnly IndexDate { get; set; }
    public double Probability { get; set; }
    public double RawScore { get; set; }
    public string Band { get; set; } = "";
    public string TopFactorsJson { get; set; } = "[]";
    public string FeaturesJson { get; set; } = "{}";
    public string FeatureSnapshotHash { get; set; } = "";
    public string Trigger { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public class CareGapRow
{
    public long Id { get; set; }
    public string MemberId { get; set; } = "";
    public string RuleId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ConditionName { get; set; } = "";
    public string TestName { get; set; } = "";
    public DateOnly? LastTestDate { get; set; }
    public DateOnly DueDate { get; set; }
    public double MonthsOverdue { get; set; }
    public string Source { get; set; } = "";
    public string RuleSetVersion { get; set; } = "";
    public string Status { get; set; } = "OPEN";
    public DateTimeOffset DetectedAt { get; set; }
}

public class OutreachTask
{
    public long Id { get; set; }
    public string MemberId { get; set; } = "";
    public double Priority { get; set; }
    public int OpenGaps { get; set; }
    public double RiskProbability { get; set; }
    public string RiskModelVersion { get; set; } = "";
    public string ReasonsJson { get; set; } = "[]";
    /// <summary>PENDING_REVIEW, APPROVED, REJECTED. Never sent to the member without review.</summary>
    public string Status { get; set; } = "PENDING_REVIEW";
    public string? ReviewedBy { get; set; }
    public string? ReviewNote { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

// ---------------- governance ----------------
public class AuditLogRow
{
    public long Seq { get; set; }
    public DateTimeOffset At { get; set; }
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string EntityId { get; set; } = "";
    public string Payload { get; set; } = "";
    public string PrevHash { get; set; } = "";
    public string Hash { get; set; } = "";
}

public class Notification
{
    public long Id { get; set; }
    public string? UserId { get; set; }
    public string? MemberId { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? Link { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}

public class SystemSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}
