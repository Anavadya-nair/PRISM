using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Prism.Api.Controllers;
using Prism.Api.Data;
using Prism.Core.Workflow;

namespace Prism.Api.Services;

/// <summary>Creates claims from the portal (policyholder reimbursement) or staff intake (cashless / TPA). Idempotent per member + key.</summary>
public class ClaimIntake
{
    private static readonly string[] AllowedUploadExtensions = { ".pdf", ".jpg", ".jpeg", ".png" };
    private const long MaxUploadBytes = 10 * 1024 * 1024;

    private readonly PrismDbContext _db;
    private readonly ReferenceData _ref;
    private readonly AuditService _audit;
    private readonly Clock _clock;
    private readonly IConfiguration _cfg;
    private readonly IWebHostEnvironment _env;
    private readonly ClaimProcessor _processor;
    private readonly WorkerSignal _signal;

    public ClaimIntake(PrismDbContext db, ReferenceData reference, AuditService audit, Clock clock, IConfiguration cfg, IWebHostEnvironment env, ClaimProcessor processor, WorkerSignal signal)
    {
        _db = db; _ref = reference; _audit = audit; _clock = clock; _cfg = cfg; _env = env; _processor = processor; _signal = signal;
    }

    public async Task<(Claim? Claim, bool Created, string? Error)> CreateAsync(SubmitClaimDto dto, string memberId, string source, string actor)
    {
        var key = $"{memberId}:{dto.IdempotencyKey}";
        var existing = await _db.Claims.AsNoTracking().FirstOrDefaultAsync(c => c.IdempotencyKey == key);
        if (existing is not null) return (existing, false, null);

        var member = await _db.Members.AsNoTracking().FirstOrDefaultAsync(m => m.Id == memberId);
        if (member is null) return (null, false, "member not found");
        var policy = await _db.Policies.AsNoTracking().Where(p => p.MemberId == memberId).OrderByDescending(p => p.InceptionDate).FirstOrDefaultAsync();
        if (policy is null) return (null, false, "member has no policy");
        var provider = await _db.Providers.AsNoTracking().FirstOrDefaultAsync(p => p.Id == dto.ProviderId);
        if (provider is null) return (null, false, "unknown provider");
        if (dto.ClaimType == "CASHLESS" && !provider.Network) return (null, false, "cashless claims are only possible at network hospitals");

        var pkg = _ref.Catalog.Packages[dto.PackageCode];
        var items = dto.Items.Select((i, n) => new ClaimItem
        {
            LineNo = n + 1, Category = i.Category, Description = string.IsNullOrWhiteSpace(i.Description) ? i.Category : i.Description.Trim(),
            Quantity = i.Quantity, UnitPrice = Math.Round(i.UnitPrice, 2), Amount = Math.Round(i.Quantity * i.UnitPrice, 2, MidpointRounding.AwayFromZero),
        }).ToList();
        var seq = await _db.Claims.CountAsync() + 1;
        var claim = new Claim
        {
            Id = "CLM-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)),
            ClaimNumber = $"CLM-{dto.AdmissionDate.Year}-{source[0]}{seq:D6}",
            MemberId = memberId, PolicyId = policy.Id, ProviderId = provider.Id, ClaimType = dto.ClaimType,
            AdmissionDate = dto.AdmissionDate, DischargeDate = dto.DischargeDate, SubmittedOn = _clock.Today,
            DiagnosisCode = dto.DiagnosisCode.Trim(), DiagnosisDescription = dto.DiagnosisDescription?.Trim() ?? "",
            PackageCode = pkg.Code, ProcedureCode = pkg.ProcedureCode, IsAccident = dto.IsAccident, RoomCategory = dto.RoomCategory,
            LosDays = dto.DischargeDate.DayNumber - dto.AdmissionDate.DayNumber,
            ClaimedAmount = items.Sum(i => i.Amount), PackageBenchmark = _ref.Catalog.PackageBenchmark(pkg.Code, member.Tier),
            DocumentsSubmitted = string.Join(';', (dto.DocumentsDeclared ?? new()).Distinct()),
            PriorConditions = string.Join(';', (dto.PriorConditions ?? new()).Select(p => $"{p.Code}:{p.OnsetDate:yyyy-MM-dd}")),
            State = ClaimState.Received, IdempotencyKey = key, Source = source, CreatedAt = _clock.Now, UpdatedAt = _clock.Now, Items = items,
        };
        _db.Claims.Add(claim);
        _db.ClaimStateHistory.Add(new ClaimStateHistory { ClaimId = claim.Id, ToState = ClaimState.Received, Actor = actor, Reason = $"Submitted via {source.ToLowerInvariant()}", At = _clock.Now });
        await _db.SaveChangesAsync();
        await _audit.AppendAsync(actor, "CLAIM_SUBMITTED", "Claim", claim.Id, new { claim.ClaimNumber, claim.ClaimedAmount, source, claim.ClaimType });
        _signal.Notify();
        return (claim, true, null);
    }

    public async Task<(bool Ok, string? Error)> UploadDocumentAsync(Claim claim, string docType, IFormFile file, string actor)
    {
        var required = _ref.Catalog.RequiredDocuments.Values.SelectMany(x => x).Distinct().ToList();
        if (!required.Contains(docType)) return (false, "unknown document type");
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!AllowedUploadExtensions.Contains(ext)) return (false, "only PDF, JPG and PNG files are accepted");
        if (file.Length is <= 0 or > MaxUploadBytes) return (false, "file must be between 1 byte and 10 MB");

        // Check magic bytes, not just the extension.
        await using var ms = new MemoryStream();
        await file.CopyToAsync(ms);
        var bytes = ms.ToArray();
        var okMagic = ext == ".pdf" ? bytes.AsSpan().StartsWith("%PDF"u8)
            : ext == ".png" ? bytes.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 })
            : bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xD8, 0xFF });
        if (!okMagic) return (false, "file content does not match its type");

        var dir = Path.Combine(_env.ContentRootPath, _cfg["Storage:Directory"] ?? "storage", claim.Id);
        Directory.CreateDirectory(dir);
        var stored = Path.Combine(dir, $"{Guid.NewGuid():N}{ext}"); // never use the client's file name on disk
        await File.WriteAllBytesAsync(stored, bytes);
        _db.Documents.Add(new ClaimDocument
        {
            ClaimId = claim.Id, DocType = docType, FileName = Path.GetFileName(file.FileName), ContentType = file.ContentType ?? "",
            SizeBytes = bytes.Length, StoragePath = stored, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            UploadedBy = actor, UploadedAt = _clock.Now,
        });
        var have = claim.DocumentsSubmitted.Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        have.Add(docType);
        claim.DocumentsSubmitted = string.Join(';', have.OrderBy(x => x));
        claim.UpdatedAt = _clock.Now;
        await _db.SaveChangesAsync();
        await _audit.AppendAsync(actor, "DOCUMENT_UPLOADED", "Claim", claim.Id, new { docType, size = bytes.Length });
        await _processor.DocumentsArrivedAsync(claim);
        _signal.Notify();
        return (true, null);
    }
}
