import { useState } from "react";
import { useNavigate, useParams, useSearchParams } from "react-router-dom";
import { post } from "../api";
import { useApi, useUser } from "../hooks";
import { ClaimDetail, usePollWhileProcessing } from "../components/ClaimDetail";
import { ClaimForm } from "../components/ClaimForm";
import { Contributions, HBars } from "../components/charts";
import { A, BandBadge, Badge, Button, Card, date, Empty, ErrorBox, Grid, inputBase, inr, KV, label, Loading, Page, Pager, pct, Stat, StateBadge, Table } from "../components/ui";

const STATES = ["", "SeniorReview", "FraudReview", "AwaitingDocuments", "Received", "Adjudicated", "Approved", "PartiallyApproved", "Denied", "Ineligible", "ClosedIncomplete"];

export function ClaimsQueue() {
  const user = useUser();
  const [params, setParams] = useSearchParams();
  const defaultState = user?.roles.includes("ClaimsOfficer") ? "SeniorReview" : "";
  const state = params.get("state") ?? defaultState;
  const page = Number(params.get("page") ?? 1);
  const [search, setSearch] = useState(params.get("q") ?? "");
  const q = new URLSearchParams({ state, page: String(page), pageSize: "25", ...(params.get("q") ? { search: params.get("q")! } : {}) });
  const { data, error } = useApi(`/claims?${q}`);
  const go = (patch: Record<string, string>) => setParams({ state, page: "1", q: params.get("q") ?? "", ...patch });
  return (
    <Page title="Claims" subtitle="Senior review holds high-value claims and rule conflicts; fraud review is handled by the fraud team.">
      <div className="flex flex-wrap items-end gap-2">
        <select aria-label="Filter by status" className={`${inputBase} w-52`} value={state} onChange={e => go({ state: e.target.value })}>
          {STATES.map(s => <option key={s} value={s}>{s ? label(s) : "All statuses"}</option>)}
        </select>
        <form className="flex gap-2" onSubmit={e => { e.preventDefault(); go({ q: search }); }}>
          <input aria-label="Search" className={`${inputBase} w-72`} placeholder="Claim number, member name or package" value={search} onChange={e => setSearch(e.target.value)} />
          <Button kind="secondary" type="submit">Search</Button>
        </form>
      </div>
      <ErrorBox error={error} />
      <Card pad={false}>
        {!data ? <Loading /> : (
          <>
            <Table rows={data.items} rowKey={(r: any) => r.id} empty="No claims match." columns={[
              { header: "Claim", cell: (r: any) => <A to={`/claims/${r.id}`}>{r.claimNumber}</A> },
              { header: "Member", cell: (r: any) => r.memberName },
              { header: "Hospital", cell: (r: any) => <span className="text-ink-2">{r.providerName}</span> },
              { header: "Package", cell: (r: any) => r.packageCode },
              { header: "Admitted", cell: (r: any) => date(r.admissionDate) },
              { header: "Claimed", align: "right", cell: (r: any) => inr(r.claimedAmount) },
              { header: "Payable", align: "right", cell: (r: any) => inr(r.finalPayableAmount) },
              { header: "Fraud score", align: "right", cell: (r: any) => (r.fraudScore == null ? "—" : r.fraudScore.toFixed(3)) },
              { header: "Status", cell: (r: any) => <StateBadge state={r.state} /> },
            ]} />
            <Pager page={data.page} pageSize={data.pageSize} total={data.total} onPage={p => go({ page: String(p) })} />
          </>
        )}
      </Card>
    </Page>
  );
}

export function ClaimView() {
  const { id } = useParams();
  const user = useUser();
  const { data, error, setData, reload } = useApi(`/claims/${id}`);
  usePollWhileProcessing(data?.claim.state, reload);
  const [retryError, setRetryError] = useState<string | null>(null);
  const canRetry = user?.roles.includes("Admin") && data && ["Received", "Adjudicated"].includes(data.claim.state);
  const retry = async () => { setRetryError(null); try { await post(`/claims/${id}/retry`); reload(); } catch (e: any) { setRetryError(e.message); } };
  return (
    <Page title={data ? `Claim ${data.claim.claimNumber}` : "Claim"} subtitle={data?.claim.packageDescription}
      actions={canRetry ? <Button kind="secondary" onClick={retry}>Retry scoring now</Button> : undefined}>
      <ErrorBox error={error ?? retryError} />
      {data ? <ClaimDetail d={data} staff onChange={setData} /> : !error && <Loading />}
    </Page>
  );
}

export function Intake() {
  const nav = useNavigate();
  return (
    <Page title="Cashless claim intake" subtitle="Key in a cashless request received from a network hospital or TPA.">
      <ClaimForm mode="intake" onCreated={id => nav(`/claims/${id}`)} />
    </Page>
  );
}

const STATE_ORDER = ["Approved", "PartiallyApproved", "Denied", "Ineligible", "SeniorReview", "FraudReview", "AwaitingDocuments", "ClosedIncomplete", "Received", "Adjudicated"];

export function Stats() {
  const { data: s, error } = useApi("/claims/stats");
  if (error) return <Page title="Workflow metrics"><ErrorBox error={error} /></Page>;
  if (!s) return <Loading />;
  const byState = STATE_ORDER.filter(k => s.byState[k]).map(k => ({ state: label(k), count: s.byState[k] }));
  const fmtSec = (v: number) => (v < 120 ? `${v.toFixed(1)} s` : `${(v / 60).toFixed(1)} min`);
  return (
    <Page title="Workflow metrics" subtitle="Straight-through processing and decision speed. Objective: cashless decisions within 1 hour.">
      <Grid>
        <Stat label="Claims" value={s.total.toLocaleString("en-IN")} hint={`${s.finalised.toLocaleString("en-IN")} decided`} />
        <Stat label="Straight-through rate" value={pct(s.straightThroughRate)} hint={`${s.automated.toLocaleString("en-IN")} of ${s.routed.toLocaleString("en-IN")} routed claims decided automatically`} />
        <Stat label="Decision time p50 / p95" value={`${fmtSec(s.decisionLatencySeconds.p50)} / ${fmtSec(s.decisionLatencySeconds.p95)}`} hint={`Automatic decisions, n = ${s.decisionLatencySeconds.n}`} />
        <Stat label="Reviewer overrides" value={s.humanOverrides} hint={`${s.waitingForFraudScore} waiting for a fraud score`} />
      </Grid>
      <div className="grid gap-5 lg:grid-cols-3">
        <Card title="Claims by status" className="lg:col-span-2">
          <HBars data={byState} cat="state" y="count" name="Claims" />
        </Card>
        <Card title="Money">
          <KV items={[["Claimed (paid claims)", inr(s.amounts.claimed)], ["Payable", inr(s.amounts.payable)],
            ["Paid / claimed", pct(s.amounts.claimed ? s.amounts.payable / s.amounts.claimed : 0)]]} />
          <p className="mt-3 text-xs text-ink-2">Latency is measured from receipt to the automatic decision. Claims loaded in bulk at start-up queue behind each other,
            so their latency reflects the backlog, not the per-claim processing time.</p>
        </Card>
      </div>
    </Page>
  );
}

export function Members() {
  const [params, setParams] = useSearchParams();
  const page = Number(params.get("page") ?? 1);
  const [search, setSearch] = useState(params.get("q") ?? "");
  const user = useUser();
  const admin = user?.roles.includes("Admin");
  const q = new URLSearchParams({ page: String(page), pageSize: "25", ...(params.get("q") ? { search: params.get("q")! } : {}) });
  const { data, error } = useApi(`/members?${q}`);
  return (
    <Page title="Members">
      <form className="flex gap-2" onSubmit={e => { e.preventDefault(); setParams({ q: search, page: "1" }); }}>
        <input aria-label="Search members" className={`${inputBase} w-72`} placeholder="Name, member ID or city" value={search} onChange={e => setSearch(e.target.value)} />
        <Button kind="secondary" type="submit">Search</Button>
      </form>
      <ErrorBox error={error} />
      <Card pad={false}>
        {!data ? <Loading /> : (
          <>
            <Table rows={data.items} rowKey={(r: any) => r.id} columns={[
              { header: "Member", cell: (r: any) => <A to={`/members/${r.id}`}>{r.name}</A> },
              { header: "Age", align: "right", cell: (r: any) => r.age },
              { header: "Gender", cell: (r: any) => r.gender },
              { header: "City", cell: (r: any) => r.city },
              { header: "Policy", cell: (r: any) => (r.policy ? `${r.policy.policyNumber} · ${r.policy.productCode}` : "—") },
              { header: "Sum insured", align: "right", cell: (r: any) => inr(r.policy?.sumInsured) },
              ...(admin ? [{ header: "Risk band", cell: (r: any) => <BandBadge band={r.riskBand} /> }] : []),
            ]} />
            <Pager page={data.page} pageSize={data.pageSize} total={data.total} onPage={p => setParams({ q: params.get("q") ?? "", page: String(p) })} />
          </>
        )}
      </Card>
    </Page>
  );
}

export function MemberView() {
  const { id } = useParams();
  const { data: m, error, reload } = useApi(`/members/${id}`);
  const [busy, setBusy] = useState(false);
  const [scoreError, setScoreError] = useState<string | null>(null);
  if (error) return <Page title="Member"><ErrorBox error={error} /></Page>;
  if (!m) return <Loading />;
  const latest = m.risk?.[0];
  const rescore = async () => {
    setBusy(true); setScoreError(null);
    try { await post(`/members/${id}/risk`); reload(); } catch (e: any) { setScoreError(e.message); } finally { setBusy(false); }
  };
  return (
    <Page title={m.member.name} subtitle={`${m.member.id} · ${m.member.age} years · ${m.member.gender} · ${m.member.city}, ${m.member.state}`}>
      <div className="grid gap-5 lg:grid-cols-2">
        <Card title="Policies" pad={false}>
          <Table rows={m.policies} rowKey={(r: any) => r.id} columns={[
            { header: "Policy", cell: (r: any) => r.policyNumber },
            { header: "Product", cell: (r: any) => r.productName },
            { header: "Sum insured", align: "right", cell: (r: any) => inr(r.sumInsured) },
            { header: "Since", cell: (r: any) => date(r.inceptionDate) },
            { header: "Lapsed", cell: (r: any) => date(r.lapseDate) },
          ]} />
        </Card>
        <Card title="Claims" pad={false}>
          <Table rows={m.claims} rowKey={(r: any) => r.id} empty="No claims." columns={[
            { header: "Claim", cell: (r: any) => <A to={`/claims/${r.id}`}>{r.claimNumber}</A> },
            { header: "Admitted", cell: (r: any) => date(r.admissionDate) },
            { header: "Claimed", align: "right", cell: (r: any) => inr(r.claimedAmount) },
            { header: "Status", cell: (r: any) => <StateBadge state={r.state} /> },
          ]} />
        </Card>
      </div>

      {m.risk !== undefined && (
        <>
          <div className="rounded-md border border-brand-100 bg-brand-50 px-4 py-2.5 text-sm text-brand-700">
            Care-management view. Risk scores and clinical history are visible to care reviewers only. They are never used for claim decisions, premiums or renewals.
          </div>
          <div className="grid gap-5 lg:grid-cols-3">
            <Card title="Predicted high-cost risk (next 12 months)" actions={<Button small kind="secondary" onClick={rescore} disabled={busy}>{busy ? "Scoring…" : "Re-score"}</Button>}>
              <ErrorBox error={scoreError} />
              {latest ? (
                <KV items={[
                  ["Probability", <span className="tabular text-lg font-semibold">{pct(latest.probability)}</span>],
                  ["Band", <BandBadge band={latest.band} />],
                  ["Index date", date(latest.indexDate)],
                  ["Model", <span className="font-mono text-xs">{latest.modelVersion}</span>],
                  ["Trigger", latest.trigger],
                  ["Snapshot hash", <span className="font-mono text-xs">{latest.featureSnapshotHash.slice(0, 16)}…</span>],
                ]} />
              ) : <Empty>Not scored yet.</Empty>}
            </Card>
            <Card title="Why this score" className="lg:col-span-2">
              {latest ? <Contributions factors={latest.topFactors} /> : <Empty>—</Empty>}
            </Card>
          </div>
          <div className="grid gap-5 lg:grid-cols-3">
            <Card title="Open care gaps" pad={false}>
              <Table rows={m.careGaps} rowKey={(r: any) => r.id} empty="No open care gaps." columns={[
                { header: "Test", cell: (r: any) => r.testName },
                { header: "For", cell: (r: any) => r.conditionName },
                { header: "Last done", cell: (r: any) => date(r.lastTestDate) },
                { header: "Overdue", align: "right", cell: (r: any) => `${r.monthsOverdue.toFixed(1)} mo` },
              ]} />
            </Card>
            <Card title="Clinical summary">
              <KV items={[
                ["Chronic conditions", m.clinical.chronicConditions.length ? m.clinical.chronicConditions.map((c: any) => c.description).join(", ") : "None recorded"],
                ["Encounters, last 12 months", Object.entries(m.clinical.encountersLast12Months).map(([k, v]) => `${k} ${v}`).join(" · ") || "None"],
                ["Cost, last 12 months", inr(m.clinical.costLast12Months)],
                ["Latest tests", m.clinical.latestTests.map((t: any) => `${t.code}: ${t.value} (${date(t.date)})`).join("; ") || "None"],
              ]} />
            </Card>
            <Card title="Consents and score history">
              <div className="mb-3 flex flex-wrap gap-2">
                {m.consents.map((c: any) => <Badge key={c.purpose} tone={c.granted ? "good" : "neutral"}>{label(c.purpose)}: {c.granted ? "granted" : "not granted"}</Badge>)}
              </div>
              <ul className="space-y-1 text-xs text-ink-2">
                {m.risk.slice(0, 6).map((r: any) => <li key={r.id} className="tabular">{date(r.createdAt)} · {pct(r.probability)} · {r.band} · {r.trigger}</li>)}
              </ul>
            </Card>
          </div>
        </>
      )}
    </Page>
  );
}
