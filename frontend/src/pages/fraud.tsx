import { useMemo, useState } from "react";
import { useApi } from "../hooks";
import { Bars, HBars } from "../components/charts";
import { A, Badge, Card, date, ErrorBox, Grid, inputBase, inr, Loading, Page, pct, Stat, Table } from "../components/ui";

export function Queue() {
  const { data, error } = useApi<any[]>("/fraud/queue");
  return (
    <Page title="Fraud review queue" subtitle="Claims held for investigation, most suspicious first. Hard-rule hits (exact duplicates) come first.">
      <ErrorBox error={error} />
      <Card pad={false}>
        {!data ? <Loading /> : (
          <Table rows={data} rowKey={r => r.summary.id} empty="The queue is empty." columns={[
            { header: "Claim", cell: r => <A to={`/claims/${r.summary.id}`}>{r.summary.claimNumber}</A> },
            { header: "Member", cell: r => r.summary.memberName },
            { header: "Hospital", cell: r => <span className="text-ink-2">{r.summary.providerName}</span> },
            { header: "Admitted", cell: r => date(r.summary.admissionDate) },
            { header: "Claimed", align: "right", cell: r => inr(r.summary.claimedAmount) },
            { header: "Score", align: "right", cell: r => r.combinedScore?.toFixed(3) ?? "—" },
            { header: "Anomaly pct.", align: "right", cell: r => pct(r.anomalyPercentile) },
            { header: "Rules", cell: r => <div className="flex flex-wrap gap-1">{(r.triggeredRules ?? []).map((t: any) => <Badge key={t.ruleId} tone={t.hard ? "bad" : "warn"}>{t.ruleId}</Badge>)}</div> },
          ]} />
        )}
      </Card>
    </Page>
  );
}

const RULE_NAMES: Record<string, string> = {
  "F-DUP-EXACT": "Exact duplicate", "F-DUP-NEAR": "Near duplicate", "F-AMT-PKG": "Amount far above package rate",
  "F-DX-MISMATCH": "Diagnosis doesn't fit package", "F-UNBUNDLE": "Unbundled line items", "F-PROV-SPIKE": "Provider volume spike",
};

export function Summary() {
  const { data: s, error } = useApi("/fraud/summary");
  if (error) return <Page title="Fraud score summary"><ErrorBox error={error} /></Page>;
  if (!s) return <Loading />;
  const hist = s.histogram.map((h: any) => ({ bin: `${h.from.toFixed(1)}–${h.to.toFixed(1)}`, count: h.count }));
  const thresholdBin = s.threshold != null ? hist[Math.min(9, Math.floor(s.threshold * 10))].bin : undefined;
  const rules = Object.entries(s.ruleCounts).map(([k, v]) => ({ rule: RULE_NAMES[k] ?? k, count: v })).sort((a: any, b: any) => b.count - a.count);
  return (
    <Page title="Fraud score summary" subtitle="Isolation Forest anomaly score combined with six transparent rules.">
      <Grid>
        <Stat label="Claims scored" value={s.scored.toLocaleString("en-IN")} />
        <Stat label="Flagged for review" value={s.flagged.toLocaleString("en-IN")} hint={pct(s.scored ? s.flagged / s.scored : 0) + " of scored"} />
        <Stat label="Threshold in force" value={s.threshold?.toFixed(4) ?? "—"} hint="Set so ~5% of volume is reviewed" />
        <Stat label="Model" value={<span className="font-mono text-sm">{s.modelVersions.join(", ")}</span>} />
      </Grid>
      <div className="grid gap-5 lg:grid-cols-2">
        <Card title="Distribution of combined scores">
          <Bars data={hist} x="bin" y="count" name="Claims" refX={thresholdBin} refLabel="threshold" />
        </Card>
        <Card title="How often each rule fires">
          <HBars data={rules} cat="rule" y="count" name="Claims" />
        </Card>
      </div>
    </Page>
  );
}

export function Providers() {
  const { data, error } = useApi<any[]>("/fraud/providers");
  const [specialty, setSpecialty] = useState("");
  const rows = useMemo(() => (data ?? []).filter(r => !specialty || r.specialty === specialty), [data, specialty]);
  const specialties = useMemo(() => [...new Set((data ?? []).map(r => r.specialty))].sort(), [data]);
  const z = (v: number) => <span className={`tabular ${v >= 2 ? "font-semibold text-red-700" : v >= 1 ? "text-amber-700" : ""}`}>{v >= 2 ? "▲ " : ""}{v.toFixed(2)}</span>;
  const top = rows.slice(0, 12).map(r => ({ name: `${r.name.split(",")[0]} (${r.city})`, z: Math.max(r.maxMonthZ, r.meanAmountZ, r.highValueShareZ) }));
  return (
    <Page title="Provider analytics" subtitle="Each hospital compared with its peer group (same specialty and city tier). z ≥ 2 means unusual against peers.">
      <ErrorBox error={error} />
      {!data ? <Loading /> : (
        <>
          <div className="flex gap-2">
            <select aria-label="Specialty" className={`${inputBase} w-56`} value={specialty} onChange={e => setSpecialty(e.target.value)}>
              <option value="">All specialties</option>
              {specialties.map(s => <option key={s} value={s}>{s}</option>)}
            </select>
          </div>
          <Card title="Most unusual providers (largest z-score of the three measures)">
            <HBars data={top} cat="name" y="z" name="Highest z-score" labelWidth={260} fmt={v => Number(v).toFixed(2)} />
          </Card>
          <Card pad={false}>
            <Table rows={rows} rowKey={r => r.id} columns={[
              { header: "Hospital", cell: r => <div><div className="font-medium">{r.name}</div><div className="text-xs text-ink-2">{r.city} · tier {r.tier} · {r.specialty}{r.network ? " · network" : ""}</div></div> },
              { header: "Claims", align: "right", cell: r => r.claims },
              { header: "Peak month", align: "right", cell: r => r.maxMonthClaims },
              { header: "z peak", align: "right", cell: r => z(r.maxMonthZ) },
              { header: "Mean amount", align: "right", cell: r => inr(r.meanAmount) },
              { header: "z amount", align: "right", cell: r => z(r.meanAmountZ) },
              { header: "High-value share", align: "right", cell: r => pct(r.highValueShare) },
              { header: "z share", align: "right", cell: r => z(r.highValueShareZ) },
              { header: "Flagged claims", align: "right", cell: r => r.flaggedClaims },
              { header: "Peers", align: "right", cell: r => r.peerGroupSize },
            ]} />
          </Card>
        </>
      )}
    </Page>
  );
}
