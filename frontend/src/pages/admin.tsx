import { useState } from "react";
import { useSearchParams } from "react-router-dom";
import { api, post, put } from "../api";
import { useApi } from "../hooks";
import { Bars, Calibration, StackedTiers } from "../components/charts";
import { A, BandBadge, Badge, Button, Card, date, dateTime, Empty, ErrorBox, Field, Grid, inputBase, inputCls, inr, KV, label, Loading, Page, Pager, pct, Stat, Table } from "../components/ui";

export function Overview() {
  const { data: d, error } = useApi("/admin/dashboard");
  const { data: s } = useApi("/claims/stats");
  if (error) return <Page title="Overview"><ErrorBox error={error} /></Page>;
  if (!d) return <Loading />;
  return (
    <Page title="Overview" subtitle="Two pipelines with a hard wall between them: claims (adjudication + fraud) and preventive care (risk + care gaps).">
      <Grid>
        <Stat label="Members" value={d.members.toLocaleString("en-IN")} hint={`${d.policies.toLocaleString("en-IN")} policies`} />
        <Stat label="Claims" value={d.claims.toLocaleString("en-IN")} hint={s ? `${pct(s.straightThroughRate)} straight-through` : undefined} />
        <Stat label="Open care gaps" value={d.openCareGaps.toLocaleString("en-IN")} hint={`${d.pendingOutreach} outreach tasks awaiting review`} />
        <Stat label="Audit log" value={d.auditRows.toLocaleString("en-IN")} hint="hash-chained rows" />
      </Grid>
      <div className="grid gap-5 lg:grid-cols-2">
        <Card title="Claims pipeline">
          <KV items={[
            ["Rule versions", d.ruleVersions.join(", ")],
            ["Fraud model", d.ml?.fraudModel ?? <Badge tone="bad">scoring service unreachable</Badge>],
            ["In senior review", s?.byState.SeniorReview ?? 0],
            ["In fraud review", s?.byState.FraudReview ?? 0],
            ["Awaiting documents", s?.byState.AwaitingDocuments ?? 0],
          ]} />
          <div className="mt-3 flex gap-4 text-sm"><A to="/claims">Claims</A><A to="/fraud">Fraud queue</A><A to="/claims/stats">Workflow metrics</A></div>
        </Card>
        <Card title="Preventive care pipeline">
          <KV items={[
            ["Risk model", d.ml?.riskModel ?? <Badge tone="bad">scoring service unreachable</Badge>],
            ["Risk assessments", d.riskAssessments.toLocaleString("en-IN")],
            ["Care-gap rules", d.careGapRules],
            ["Outreach awaiting review", d.pendingOutreach],
          ]} />
          <div className="mt-3 flex gap-4 text-sm"><A to="/admin/risk">Risk dashboard</A><A to="/admin/outreach">Outreach review</A></div>
        </Card>
      </div>
    </Page>
  );
}

export function Risk() {
  const { data: r, error, reload } = useApi("/risk/overview");
  const [msg, setMsg] = useState<string | null>(null);
  if (error) return <Page title="Risk dashboard"><ErrorBox error={error} /></Page>;
  if (!r) return <Loading />;
  const hist = r.histogram.map((h: any) => ({ bin: `${Math.round(h.from * 100)}%`, count: h.count }));
  const scoreAll = async () => { await post("/risk/score-all"); setMsg("Re-scoring all members in the background. Refresh in a minute."); };
  return (
    <Page title="Risk dashboard" subtitle="Probability that a member becomes high-cost in the next 12 months. Used only to prioritise preventive outreach."
      actions={<><Button kind="secondary" onClick={reload}>Refresh</Button><Button onClick={scoreAll}>Re-score everyone</Button></>}>
      {msg && <div className="rounded-md border border-brand-100 bg-brand-50 px-3 py-2 text-sm text-brand-700">{msg}</div>}
      <Grid>
        <Stat label="Members scored" value={`${r.scoredMembers.toLocaleString("en-IN")} / ${r.totalMembers.toLocaleString("en-IN")}`} />
        <Stat label="High band (≥ 30%)" value={(r.bands.High ?? 0).toLocaleString("en-IN")} />
        <Stat label="Medium band (10–30%)" value={(r.bands.Medium ?? 0).toLocaleString("en-IN")} />
        <Stat label="Mean probability" value={pct(r.meanProbability)} hint={r.modelVersions.join(", ")} />
      </Grid>
      <div className="grid gap-5 lg:grid-cols-2">
        <Card title="Distribution of predicted probability">
          <Bars data={hist} x="bin" y="count" name="Members" />
        </Card>
        <Card title="Risk band by age group">
          <StackedTiers data={r.bandByAge} x="ageBand" keys={["low", "medium", "high"]} names={["Low", "Medium", "High"]} />
          <p className="mt-1 text-xs text-ink-2">Fairness check: age is a genuine cost driver, so the high band skews older. See the evaluation report for per-group precision and recall.</p>
        </Card>
      </div>
      <Card title="Highest-risk members" pad={false}>
        <Table rows={r.topMembers} rowKey={(x: any) => x.memberId} columns={[
          { header: "Member", cell: (x: any) => <A to={`/members/${x.memberId}`}>{x.name}</A> },
          { header: "Age", align: "right", cell: (x: any) => x.age },
          { header: "Probability", align: "right", cell: (x: any) => pct(x.probability) },
          { header: "Band", cell: (x: any) => <BandBadge band={x.band} /> },
          { header: "Open gaps", align: "right", cell: (x: any) => x.openGaps },
          { header: "Main drivers", cell: (x: any) => <span className="text-ink-2">{x.topFactors.filter((f: any) => f.shap > 0).slice(0, 3).map((f: any) => f.label).join(", ")}</span> },
        ]} />
      </Card>
    </Page>
  );
}

export function Outreach() {
  const [status, setStatus] = useState("PENDING_REVIEW");
  const { data, error, reload } = useApi(`/outreach?status=${status}`);
  const [notes, setNotes] = useState<Record<number, string>>({});
  const [rowError, setRowError] = useState<string | null>(null);
  const [rebuild, setRebuild] = useState<any>(null);
  const review = async (id: number, approve: boolean) => {
    setRowError(null);
    try { await post(`/outreach/${id}/review`, { approve, note: notes[id] ?? null }); reload(); } catch (e: any) { setRowError(e.message); }
  };
  const doRebuild = async () => { setRebuild(await post("/outreach/rebuild")); reload(); };
  return (
    <Page title="Outreach review" subtitle="Care gaps for consenting members, ranked by priority. Nothing reaches a member until a reviewer approves it."
      actions={<Button kind="secondary" onClick={doRebuild}>Re-run care-gap rules</Button>}>
      {rebuild && <div className="rounded-md border border-brand-100 bg-brand-50 px-3 py-2 text-sm text-brand-700">Care gaps rebuilt: {JSON.stringify(rebuild)}</div>}
      <div className="flex gap-2">
        {["PENDING_REVIEW", "APPROVED", "REJECTED"].map(s => (
          <Button key={s} small kind={s === status ? "primary" : "secondary"} onClick={() => setStatus(s)}>{label(s)}</Button>
        ))}
      </div>
      <ErrorBox error={error ?? rowError} />
      {!data ? <Loading /> : data.tasks.length === 0 ? <Card><Empty>No tasks.</Empty></Card> : (
        <Card pad={false} title={`${data.tasks.length} tasks · ${data.openGaps} open gaps overall`}>
          <ul className="divide-y divide-slate-100">
            {data.tasks.map((t: any) => (
              <li key={t.id} className="grid gap-3 px-4 py-3 md:grid-cols-[1fr_auto]">
                <div className="text-sm">
                  <div className="flex flex-wrap items-center gap-2">
                    <A to={`/members/${t.memberId}`}>{t.name}</A>
                    <span className="text-ink-2">{t.age} years</span>
                    <Badge tone="info">priority {t.priority.toFixed(2)}</Badge>
                    {t.riskProbability != null && <span className="text-xs text-ink-2">risk {pct(t.riskProbability)}</span>}
                  </div>
                  <ul className="mt-1 space-y-0.5 text-ink-2">
                    {t.reasons.map((g: any) => <li key={g.ruleId}>{g.testName} for {g.name.toLowerCase()} · {g.lastTestDate ? `last ${date(g.lastTestDate)}` : "never recorded"} · {g.monthsOverdue.toFixed(1)} months overdue</li>)}
                  </ul>
                  {t.status !== "PENDING_REVIEW" && <div className="mt-1 text-xs text-ink-2">{label(t.status)} by {t.reviewedBy} on {dateTime(t.reviewedAt)}{t.reviewNote && ` — ${t.reviewNote}`}</div>}
                </div>
                {t.status === "PENDING_REVIEW" && (
                  <div className="flex items-start gap-2">
                    <input aria-label="Review note" className={`${inputBase} w-48`} placeholder="Note (optional)" value={notes[t.id] ?? ""} onChange={e => setNotes(n => ({ ...n, [t.id]: e.target.value }))} />
                    <Button small onClick={() => review(t.id, true)}>Approve</Button>
                    <Button small kind="secondary" onClick={() => review(t.id, false)}>Reject</Button>
                  </div>
                )}
              </li>
            ))}
          </ul>
        </Card>
      )}
    </Page>
  );
}

const SETTING_HELP: Record<string, string> = {
  "Fraud.Threshold": "Between 0 and 1",
  "Routing.SeniorReviewValueThreshold": "Rupees",
  "Documents.TimeoutDays": "1 to 365",
  "Risk.RescoreOnNewAdmission": "true or false",
};

export function Settings() {
  const { data, error, reload } = useApi<any[]>("/admin/settings");
  const [edits, setEdits] = useState<Record<string, string>>({});
  const [msg, setMsg] = useState<string | null>(null);
  const [err, setErr] = useState<string | null>(null);
  const save = async (key: string) => {
    setErr(null); setMsg(null);
    try { await put(`/admin/settings/${encodeURIComponent(key)}`, { value: edits[key] }); setMsg(`${key} saved.`); setEdits(e => { const n = { ...e }; delete n[key]; return n; }); reload(); }
    catch (e: any) { setErr(e.message); }
  };
  return (
    <Page title="Settings" subtitle="Operational thresholds. Every change is written to the audit log.">
      <ErrorBox error={error ?? err} />
      {msg && <div className="text-sm text-green-800">✓ {msg}</div>}
      {!data ? <Loading /> : data.map(s => (
        <Card key={s.key} title={<span className="font-mono">{s.key}</span>}>
          <p className="mb-3 text-sm text-ink-2">{s.description}</p>
          <div className="flex flex-wrap items-end gap-2">
            <Field label={`Value (${SETTING_HELP[s.key] ?? ""})`}>
              <input className={`${inputBase} w-48`} value={edits[s.key] ?? s.value} onChange={e => setEdits(x => ({ ...x, [s.key]: e.target.value }))} />
            </Field>
            <Button disabled={edits[s.key] == null || edits[s.key] === s.value} onClick={() => save(s.key)}>Save</Button>
            <span className="text-xs text-ink-2">Last changed {dateTime(s.updatedAt)}{s.updatedBy ? ` by ${s.updatedBy}` : ""}</span>
          </div>
        </Card>
      ))}
    </Page>
  );
}

export function Policy() {
  const { data, error } = useApi<any[]>("/admin/policy-versions");
  const { data: packages } = useApi<any[]>("/admin/packages");
  return (
    <Page title="Policy rules" subtitle="Versioned rule parameters. A claim is judged by the version in force on its admission date.">
      <ErrorBox error={error} />
      {!data ? <Loading /> : (
        <div className="grid gap-5 lg:grid-cols-2">
          {data.map(v => (
            <Card key={v.id} title={`${v.productName} · ${v.version}`} actions={<span className="text-xs text-ink-2">from {date(v.effectiveFrom)}</span>} pad={false}>
              <Table rows={v.rules} rowKey={(r: any) => r.key} columns={[
                { header: "Parameter", cell: (r: any) => <span className="font-mono text-xs">{r.key}</span> },
                { header: "Value", cell: (r: any) => <span className="tabular">{r.value}</span> },
                { header: "Clause", cell: (r: any) => r.clause },
              ]} />
            </Card>
          ))}
        </div>
      )}
      <Card title="Package rates (team-built reference table)" pad={false}>
        {!packages ? <Loading /> : (
          <Table rows={packages} rowKey={(p: any) => p.code} columns={[
            { header: "Code", cell: (p: any) => <span className="font-mono text-xs">{p.code}</span> },
            { header: "Package", cell: (p: any) => p.description },
            { header: "Specialty", cell: (p: any) => p.specialty },
            { header: "Base rate", align: "right", cell: (p: any) => inr(p.baseRateInr) },
            { header: "Typical stay", align: "right", cell: (p: any) => `${p.typicalLos} d` },
            { header: "Diagnoses", cell: (p: any) => <span className="text-xs text-ink-2">{p.allowedDiagnoses.replaceAll(";", ", ")}</span> },
          ]} />
        )}
      </Card>
    </Page>
  );
}

export function Models() {
  const { data, error } = useApi("/admin/models");
  if (error) return <Page title="Models"><ErrorBox error={error} /></Page>;
  if (!data) return <Loading />;
  const risk = data.live?.risk;
  const fraud = data.live?.fraud;
  return (
    <Page title="Models" subtitle="Models served by the scoring service, and every version that has produced a stored score.">
      {!data.live && <ErrorBox error="The scoring service is unreachable. New claims wait in Adjudicated and are retried automatically." />}
      <div className="grid gap-5 lg:grid-cols-2">
        {risk && (
          <Card title="High-cost risk model" actions={<span className="font-mono text-xs text-ink-2">{risk.model_version}</span>}>
            <Grid cols={2}>
              <Stat label="PR-AUC (test)" value={risk.metrics.pr_auc.toFixed(3)} hint={`ROC-AUC ${risk.metrics.roc_auc.toFixed(3)}`} />
              <Stat label="Brier score" value={risk.metrics.brier.toFixed(4)} hint={`${risk.metrics.brier_uncalibrated.toFixed(4)} before calibration`} />
              <Stat label="High band precision" value={pct(risk.metrics.at_high_band.precision)} hint={`recall ${pct(risk.metrics.at_high_band.recall)}`} />
              <Stat label="Medium+ precision" value={pct(risk.metrics.at_medium_band.precision)} hint={`recall ${pct(risk.metrics.at_medium_band.recall)}`} />
            </Grid>
            <div className="mt-4 text-xs font-medium uppercase tracking-wide text-ink-2">Calibration on the 2025 test year</div>
            <Calibration points={risk.metrics.calibration_curve} />
          </Card>
        )}
        {fraud && (
          <Card title="Fraud anomaly model" actions={<span className="font-mono text-xs text-ink-2">{fraud.model_version}</span>}>
            <KV items={[
              ["Algorithm", "Isolation Forest + 6 rules (noisy-OR)"],
              ["Features", fraud.features.length],
              ["Training claims", fraud.train_claims.toLocaleString("en-IN")],
              ["Trained on claims before", date(fraud.split_date)],
              ["Review capacity", pct(fraud.capacity_rate, 0)],
              ["Threshold", fraud.threshold.toFixed(4)],
              ["Trained at", dateTime(fraud.trained_at)],
            ]} />
          </Card>
        )}
      </div>
      <Card title="Model registry" pad={false}>
        <Table rows={data.registered} rowKey={(m: any) => m.id} columns={[
          { header: "Kind", cell: (m: any) => label(m.kind) },
          { header: "Version", cell: (m: any) => <span className="font-mono text-xs">{m.version}</span> },
          { header: "First used", cell: (m: any) => dateTime(m.firstSeenAt) },
        ]} />
      </Card>
    </Page>
  );
}

export function Audit() {
  const [params, setParams] = useSearchParams();
  const page = Number(params.get("page") ?? 1);
  const [entity, setEntity] = useState(params.get("entity") ?? "");
  const q = new URLSearchParams({ page: String(page), pageSize: "50", ...(params.get("entity") ? { entityId: params.get("entity")! } : {}) });
  const { data, error } = useApi(`/admin/audit?${q}`);
  const [verify, setVerify] = useState<any>(null);
  const [busy, setBusy] = useState(false);
  const runVerify = async () => { setBusy(true); try { setVerify(await api("/admin/audit/verify")); } finally { setBusy(false); } };
  return (
    <Page title="Audit log" subtitle="Append-only. Each row stores the hash of the one before it, so any edit or deletion breaks the chain."
      actions={<Button onClick={runVerify} disabled={busy}>{busy ? "Verifying…" : "Verify chain"}</Button>}>
      {verify && (
        <div className={`rounded-md border px-3 py-2 text-sm ${verify.valid ? "border-green-200 bg-green-50 text-green-900" : "border-red-200 bg-red-50 text-red-900"}`}>
          {verify.valid ? "✓" : "✕"} {verify.message} ({verify.checked.toLocaleString("en-IN")} rows checked{verify.firstBrokenSeq ? `, first broken at #${verify.firstBrokenSeq}` : ""})
        </div>
      )}
      <form className="flex gap-2" onSubmit={e => { e.preventDefault(); setParams({ entity, page: "1" }); }}>
        <input aria-label="Entity ID" className={`${inputBase} w-72`} placeholder="Filter by entity ID (claim, member, user)" value={entity} onChange={e => setEntity(e.target.value)} />
        <Button kind="secondary" type="submit">Filter</Button>
      </form>
      <ErrorBox error={error} />
      <Card pad={false}>
        {!data ? <Loading /> : (
          <>
            <Table rows={data.items} rowKey={(r: any) => r.seq} columns={[
              { header: "#", align: "right", cell: (r: any) => r.seq },
              { header: "When", cell: (r: any) => dateTime(r.at) },
              { header: "Action", cell: (r: any) => <Badge>{r.action}</Badge> },
              { header: "Entity", cell: (r: any) => <span className="text-xs">{r.entityType} <span className="font-mono">{r.entityId}</span></span> },
              { header: "Actor", cell: (r: any) => <span className="font-mono text-xs text-ink-2">{r.actor.length > 20 ? r.actor.slice(0, 18) + "…" : r.actor}</span> },
              { header: "Hash", cell: (r: any) => <span className="font-mono text-xs text-ink-2" title={r.hash}>{r.hash.slice(0, 12)}…</span> },
            ]} />
            <Pager page={data.page} pageSize={data.pageSize} total={data.total} onPage={p => setParams({ entity: params.get("entity") ?? "", page: String(p) })} />
          </>
        )}
      </Card>
    </Page>
  );
}

export function Users() {
  const { data, error, reload } = useApi<any[]>("/admin/users");
  const [form, setForm] = useState({ email: "", fullName: "", role: "ClaimsOfficer", password: "", memberId: "" });
  const [err, setErr] = useState<string | null>(null);
  const create = async (e: React.FormEvent) => {
    e.preventDefault(); setErr(null);
    try { await post("/admin/users", { ...form, memberId: form.memberId || null }); setForm({ email: "", fullName: "", role: "ClaimsOfficer", password: "", memberId: "" }); reload(); }
    catch (x: any) { setErr(x.message); }
  };
  const f = (k: keyof typeof form) => ({ value: form[k], onChange: (e: any) => setForm(s => ({ ...s, [k]: e.target.value })) });
  return (
    <Page title="Users">
      <Card title="Add a user">
        <form onSubmit={create} className="grid gap-3 md:grid-cols-5">
          <Field label="Email"><input className={inputCls} type="email" required {...f("email")} /></Field>
          <Field label="Full name"><input className={inputCls} required {...f("fullName")} /></Field>
          <Field label="Role">
            <select className={inputCls} {...f("role")}>
              {["Policyholder", "ClaimsOfficer", "FraudAnalyst", "Admin"].map(r => <option key={r} value={r}>{label(r)}</option>)}
            </select>
          </Field>
          <Field label="Password" hint="8+ characters: upper, lower, digit and symbol"><input className={inputCls} type="password" required {...f("password")} /></Field>
          {form.role === "Policyholder" && <Field label="Member ID"><input className={inputCls} required {...f("memberId")} /></Field>}
          <div className="flex items-end gap-3 md:col-span-5"><Button type="submit">Create user</Button><ErrorBox error={err} /></div>
        </form>
      </Card>
      <ErrorBox error={error} />
      <Card pad={false}>
        {!data ? <Loading /> : (
          <Table rows={data} rowKey={u => u.id} columns={[
            { header: "Email", cell: u => u.email },
            { header: "Name", cell: u => u.fullName },
            { header: "Role", cell: u => u.roles.map(label).join(", ") },
            { header: "Member", cell: u => u.memberId ? <A to={`/members/${u.memberId}`}>{u.memberId.slice(0, 8)}…</A> : "—" },
            { header: "Locked until", cell: u => (u.lockoutEnd && new Date(u.lockoutEnd) > new Date() ? dateTime(u.lockoutEnd) : "—") },
          ]} />
        )}
      </Card>
    </Page>
  );
}
