using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Prism.Api.Data;

public class PrismDbContext : IdentityDbContext<AppUser>
{
    public PrismDbContext(DbContextOptions<PrismDbContext> options) : base(options) { }

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Member> Members => Set<Member>();
    public DbSet<Provider> Providers => Set<Provider>();
    public DbSet<PolicyVersion> PolicyVersions => Set<PolicyVersion>();
    public DbSet<PolicyRuleRow> PolicyRules => Set<PolicyRuleRow>();
    public DbSet<PackageRateRow> PackageRates => Set<PackageRateRow>();
    public DbSet<Policy> Policies => Set<Policy>();
    public DbSet<PedDeclaration> PedDeclarations => Set<PedDeclaration>();
    public DbSet<Consent> Consents => Set<Consent>();
    public DbSet<ConditionRow> Conditions => Set<ConditionRow>();
    public DbSet<EncounterRow> Encounters => Set<EncounterRow>();
    public DbSet<ObservationRow> Observations => Set<ObservationRow>();
    public DbSet<MedicationRow> Medications => Set<MedicationRow>();
    public DbSet<Claim> Claims => Set<Claim>();
    public DbSet<ClaimItem> ClaimItems => Set<ClaimItem>();
    public DbSet<ClaimStateHistory> ClaimStateHistory => Set<ClaimStateHistory>();
    public DbSet<AdjudicationResultRow> AdjudicationResults => Set<AdjudicationResultRow>();
    public DbSet<RuleTraceRow> RuleTraces => Set<RuleTraceRow>();
    public DbSet<FraudScoreRow> FraudScores => Set<FraudScoreRow>();
    public DbSet<ClaimDecision> ClaimDecisions => Set<ClaimDecision>();
    public DbSet<ClaimDocument> Documents => Set<ClaimDocument>();
    public DbSet<ModelVersionRow> ModelVersions => Set<ModelVersionRow>();
    public DbSet<RiskAssessment> RiskAssessments => Set<RiskAssessment>();
    public DbSet<CareGapRow> CareGaps => Set<CareGapRow>();
    public DbSet<OutreachTask> OutreachTasks => Set<OutreachTask>();
    public DbSet<AuditLogRow> AuditLog => Set<AuditLogRow>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<SystemSetting> Settings => Set<SystemSetting>();

    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        // Money is fixed-point. SQLite has no decimal type, so store paise as INTEGER there (exact, sortable);
        // other providers use numeric(18,2).
        if (Database.IsSqlite())
        {
            b.Properties<decimal>().HaveConversion<PaiseConverter>();
            b.Properties<decimal?>().HaveConversion<NullablePaiseConverter>();
            // SQLite compares DateTimeOffset as text; store UTC ticks so ordering and filtering work server-side.
            b.Properties<DateTimeOffset>().HaveConversion<UtcTicksConverter>();
            b.Properties<DateTimeOffset?>().HaveConversion<NullableUtcTicksConverter>();
        }
        else
        {
            b.Properties<decimal>().HavePrecision(18, 2);
        }
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<RefreshToken>().HasIndex(x => x.TokenHash).IsUnique();
        b.Entity<Member>().HasKey(x => x.Id);
        b.Entity<Member>().Ignore(x => x.FullName);
        b.Entity<Provider>().HasKey(x => x.Id);
        b.Entity<PolicyVersion>().HasIndex(x => x.Version).IsUnique();
        b.Entity<PolicyVersion>().HasMany(x => x.Rules).WithOne().HasForeignKey(r => r.PolicyVersionId);
        b.Entity<PackageRateRow>().HasKey(x => x.Code);
        b.Entity<Policy>().HasKey(x => x.Id);
        b.Entity<Policy>().HasIndex(x => x.MemberId);
        b.Entity<PedDeclaration>().HasIndex(x => x.PolicyId);
        b.Entity<Consent>().HasIndex(x => new { x.MemberId, x.Purpose });
        b.Entity<ConditionRow>().HasIndex(x => x.MemberId);
        b.Entity<EncounterRow>().HasKey(x => x.Id);
        b.Entity<EncounterRow>().HasIndex(x => new { x.MemberId, x.Start });
        b.Entity<ObservationRow>().HasIndex(x => new { x.MemberId, x.Date });
        b.Entity<MedicationRow>().HasIndex(x => x.MemberId);

        b.Entity<Claim>().HasKey(x => x.Id);
        b.Entity<Claim>().HasIndex(x => x.IdempotencyKey).IsUnique();
        b.Entity<Claim>().HasIndex(x => x.State);
        b.Entity<Claim>().HasIndex(x => new { x.MemberId, x.AdmissionDate });
        b.Entity<Claim>().HasIndex(x => new { x.ProviderId, x.SubmittedOn });
        // State is a concurrency token: two writers (worker + reviewer) can never both move the same claim.
        b.Entity<Claim>().Property(x => x.State).HasConversion<string>().HasMaxLength(32).IsConcurrencyToken();
        b.Entity<Claim>().HasMany(x => x.Items).WithOne().HasForeignKey(i => i.ClaimId);
        b.Entity<ClaimStateHistory>().Property(x => x.FromState).HasConversion<string>();
        b.Entity<ClaimStateHistory>().Property(x => x.ToState).HasConversion<string>();
        b.Entity<ClaimStateHistory>().HasIndex(x => x.ClaimId);
        b.Entity<AdjudicationResultRow>().HasIndex(x => x.ClaimId);
        b.Entity<AdjudicationResultRow>().HasMany(x => x.Trace).WithOne().HasForeignKey(t => t.AdjudicationResultId);
        b.Entity<FraudScoreRow>().HasIndex(x => x.ClaimId);
        b.Entity<ClaimDecision>().HasIndex(x => x.ClaimId);
        b.Entity<ClaimDocument>().HasIndex(x => x.ClaimId);
        b.Entity<ModelVersionRow>().HasIndex(x => x.Version).IsUnique();
        b.Entity<RiskAssessment>().HasIndex(x => new { x.MemberId, x.CreatedAt });
        b.Entity<CareGapRow>().HasIndex(x => new { x.MemberId, x.Status });
        b.Entity<OutreachTask>().HasIndex(x => x.Status);
        b.Entity<AuditLogRow>().HasKey(x => x.Seq);
        b.Entity<AuditLogRow>().Property(x => x.Seq).ValueGeneratedNever();
        b.Entity<Notification>().HasIndex(x => x.UserId);
        b.Entity<Notification>().HasIndex(x => x.MemberId);
        b.Entity<SystemSetting>().HasKey(x => x.Key);
    }

    private sealed class PaiseConverter() : ValueConverter<decimal, long>(v => (long)Math.Round(v * 100m, MidpointRounding.AwayFromZero), v => v / 100m);
    private sealed class NullablePaiseConverter() : ValueConverter<decimal?, long?>(
        v => v.HasValue ? (long)Math.Round(v.Value * 100m, MidpointRounding.AwayFromZero) : null, v => v.HasValue ? v.Value / 100m : null);
    private sealed class UtcTicksConverter() : ValueConverter<DateTimeOffset, long>(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
    private sealed class NullableUtcTicksConverter() : ValueConverter<DateTimeOffset?, long?>(
        v => v.HasValue ? v.Value.UtcTicks : null, v => v.HasValue ? new DateTimeOffset(v.Value, TimeSpan.Zero) : null);
}
