using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Prism.Core.Audit;

public sealed record AuditRecord(long Seq, DateTimeOffset At, string Actor, string Action, string EntityType, string EntityId, string Payload, string PrevHash, string Hash);

public sealed record ChainVerification(bool Valid, long Checked, long? FirstBrokenSeq, string Message);

/// <summary>Append-only audit chain: each row stores the hash of the previous row, so any edit or deletion is detectable.</summary>
public static class HashChain
{
    public static readonly string Genesis = new('0', 64);

    public static string Canonical(long seq, DateTimeOffset at, string actor, string action, string entityType, string entityId, string payload, string prevHash) =>
        string.Join('|', prevHash, seq.ToString(CultureInfo.InvariantCulture),
            at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture),
            actor, action, entityType, entityId, payload);

    public static string Compute(long seq, DateTimeOffset at, string actor, string action, string entityType, string entityId, string payload, string prevHash) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(seq, at, actor, action, entityType, entityId, payload, prevHash))));

    public static ChainVerification Verify(IEnumerable<AuditRecord> ordered)
    {
        var prev = Genesis;
        long expectedSeq = 1, n = 0;
        foreach (var r in ordered)
        {
            n++;
            if (r.Seq != expectedSeq) return new(false, n, r.Seq, $"Gap in sequence: expected {expectedSeq}, found {r.Seq}");
            if (r.PrevHash != prev) return new(false, n, r.Seq, $"Row {r.Seq}: previous-hash link broken");
            var h = Compute(r.Seq, r.At, r.Actor, r.Action, r.EntityType, r.EntityId, r.Payload, r.PrevHash);
            if (h != r.Hash) return new(false, n, r.Seq, $"Row {r.Seq}: content does not match its hash (tampered)");
            prev = r.Hash;
            expectedSeq++;
        }
        return new(true, n, null, $"Chain intact: {n} rows verified");
    }
}
