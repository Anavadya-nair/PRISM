import { useEffect, useState } from "react";
import { api, post } from "../api";
import { useUser } from "../hooks";
import { A, Badge, Button, Card, ErrorBox, Field, Grid, inputCls, inr, date, dateTime, KV, label, StateBadge, Stat, Table, pct } from "./ui";
import { Contributions } from "./charts";

const CLAUSES: Record<string, string> = {
  "2.1": "Policy in force on the date of admission", "3.2": "Room rent and ICU limits", "3.3": "Proportionate deduction",
  "3.4": "Procedure sub-limits", "4.1": "Initial waiting period", "4.2": "Specific disease / procedure waiting period",
  "4.3": "Pre-existing disease waiting period", "4.4": "Moratorium and non-disclosure", "5.1": "Permanent exclusions",
  "6.2": "Non-payable items", "7.1": "Co-payment", "8.1": "Sum insured",
};

const outcomeTone = (o: string) => (o === "PASS" ? "good" : o === "FAIL" ? "bad" : o === "APPLIED" || o === "FLAG" ? "warn" : "neutral") as any;

/**
 * One claim, as the policyholder or as staff sees it. Staff additionally see the fraud panel (never the member's
 * health risk: that pipeline is walled off from claims) and, when the claim is in their review queue, a decision form.
 */
export function ClaimDetail({ d, staff, onChange }: { d: any; staff: boolean; onChange: (d: any) => void }) {
  const c = d.claim;
  const adj = d.adjudication;
  const final = ["Approved", "PartiallyApproved", "Denied", "Ineligible", "ClosedIncomplete"].includes(c.state);
  return (
    <>
      <Grid>
        <Stat label="Status" value={<StateBadge state={c.state} />} hint={c.source === "INTAKE" ? "Cashless intake" : c.source === "PORTAL" ? "Submitted online" : "Imported"} />
        <Stat label="Claimed" value={inr(c.claimedAmount)} hint={`Package benchmark ${inr(c.packageBenchmark)}`} />
        <Stat label={final ? "Payable" : "Payable (rules)"} value={inr(c.finalPayableAmount ?? adj?.payableAmount)} hint={adj ? `Rules ${adj.ruleVersion}` : "Not adjudicated yet"} />
        <Stat label="Stay" value={`${c.losDays} day${c.losDays === 1 ? "" : "s"}`} hint={`${date(c.admissionDate)} → ${date(c.dischargeDate)}`} />
      </Grid>

      {adj?.decision === "DENIED" || adj?.decision === "INELIGIBLE" ? (
        <div className="rounded-md border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-900">
          <div className="font-medium">✕ {label(adj.decision)} under clause {adj.denialClause} — {CLAUSES[adj.denialClause] ?? ""}</div>
          <div className="mt-0.5">{adj.denialReason}</div>
        </div>
      ) : null}
      {adj?.ruleConflict && <div className="rounded-md border border-amber-200 bg-amber-50 px-4 py-3 text-sm text-amber-900">! {adj.ruleConflict}</div>}

      <div className="grid gap-5 lg:grid-cols-5">
        <Card title="Claim" className="lg:col-span-2">
          <KV items={[
            ["Number", <span className="font-mono text-xs">{c.claimNumber}</span>],
            ["Type", label(c.claimType)],
            ["Package", `${c.packageCode} — ${c.packageDescription ?? ""}`],
            ["Diagnosis", `${c.diagnosisDescription ?? ""} (${c.diagnosisCode})`],
            ["Room", label(c.roomCategory)],
            ["Accident", c.isAccident ? "Yes" : "No"],
            ["Submitted", date(c.submittedOn)],
            ["Member", staff ? <A to={`/members/${d.member.id}`}>{d.member.name}</A> : d.member.name],
            ["Age / gender", `${d.member.age} / ${d.member.gender}`],
            ["Policy", `${d.policy.policyNumber} · ${d.policy.productName}`],
            ["Sum insured", inr(d.policy.sumInsured)],
            ["Policy since", date(d.policy.inceptionDate)],
            ["Hospital", d.provider ? `${d.provider.name}${d.provider.network ? " (network)" : ""}` : "—"],
          ]} />
        </Card>

        <Card title="How the payable amount was worked out" className="lg:col-span-3" pad={false}>
          {adj ? (
            <ol className="divide-y divide-slate-100">
              {adj.trace.map((t: any) => (
                <li key={t.step} className="grid grid-cols-[2.5rem_1fr_auto] gap-3 px-4 py-2.5 text-sm">
                  <span className="tabular text-ink-2">{t.step}.</span>
                  <div>
                    <div className="flex flex-wrap items-center gap-2">
                      <span className="font-medium">{t.ruleName}</span>
                      <Badge tone={outcomeTone(t.outcome)}>{label(t.outcome)}</Badge>
                      {t.clauseId && <span className="text-xs text-ink-2">Clause {t.clauseId} · {t.clauseTitle}</span>}
                    </div>
                    <div className="mt-0.5 text-ink-2">{t.detail}</div>
                  </div>
                  <div className="tabular text-right text-xs text-ink-2">
                    {t.amountBefore != null && t.amountAfter != null && t.amountBefore !== t.amountAfter
                      ? <><div className="line-through">{inr(t.amountBefore)}</div><div className="font-medium text-ink">{inr(t.amountAfter)}</div></>
                      : t.amountAfter != null ? inr(t.amountAfter) : null}
                  </div>
                </li>
              ))}
            </ol>
          ) : <div className="p-4 text-sm text-ink-2">This claim has not been checked against the policy rules yet.</div>}
        </Card>
      </div>

      <Card title="Bill lines" pad={false}>
        <Table rows={adj?.lines ?? d.items.map((i: any) => ({ ...i, admissible: null }))} rowKey={(r: any) => r.lineNo} columns={[
          { header: "#", cell: (r: any) => r.lineNo },
          { header: "Category", cell: (r: any) => label(r.category) },
          { header: "Description", cell: (r: any) => r.description },
          { header: "Billed", align: "right", cell: (r: any) => inr(r.amount) },
          { header: "Allowed", align: "right", cell: (r: any) => inr(r.admissible) },
          { header: "Deduction", align: "right", cell: (r: any) => r.admissible == null ? "—" : r.amount - r.admissible > 0 ? inr(r.amount - r.admissible) : "—" },
          { header: "Why", cell: (r: any) => <span className="text-ink-2">{r.note ?? ""}</span> },
        ]} />
        {adj && (
          <div className="tabular flex flex-wrap justify-end gap-6 border-t border-slate-100 px-4 py-2.5 text-sm">
            <span>Admissible <b>{inr(adj.admissibleAmount)}</b></span>
            <span>Co-pay <b>{inr(adj.copayAmount)}</b></span>
            <span>Payable <b>{inr(adj.payableAmount)}</b></span>
          </div>
        )}
      </Card>

      {staff && d.fraud && <FraudPanel f={d.fraud} />}
      {staff && c.exits?.length > 0 && !final && <DecisionForm d={d} onChange={onChange} />}

      <div className="grid gap-5 lg:grid-cols-2">
        <Card title="Documents" pad={false}>
          <div className="px-4 pt-3 text-sm">
            {c.documentsMissing.length
              ? <div className="text-amber-800">! Missing: {c.documentsMissing.map(label).join(", ")}</div>
              : <div className="text-green-800">✓ All required documents received</div>}
          </div>
          <Table rows={d.documents} rowKey={(r: any) => r.id} empty="No files uploaded." columns={[
            { header: "Type", cell: (r: any) => label(r.docType) },
            { header: "File", cell: (r: any) => r.fileName },
            { header: "Size", align: "right", cell: (r: any) => `${Math.ceil(r.sizeBytes / 1024)} KB` },
            { header: "Uploaded", cell: (r: any) => dateTime(r.uploadedAt) },
          ]} />
          {!staff && !final && <Upload claimId={c.id} missing={c.documentsMissing} onDone={onChange} />}
        </Card>
        <Card title="History" pad={false}>
          <ol className="divide-y divide-slate-100 text-sm">
            {d.history.map((h: any, i: number) => (
              <li key={i} className="px-4 py-2">
                <div className="flex items-center gap-2"><StateBadge state={h.to} /><span className="text-xs text-ink-2">{dateTime(h.at)}</span></div>
                <div className="mt-0.5 text-ink-2">{h.reason}{staff && <span className="text-xs"> · {h.actor}</span>}</div>
              </li>
            ))}
            {d.decisions.map((x: any, i: number) => (
              <li key={`d${i}`} className="bg-slate-50 px-4 py-2">
                <div className="font-medium">Decision: {label(x.decision)} · {inr(x.payableAmount)} {x.automated ? <Badge>automatic</Badge> : <Badge tone="info">reviewer</Badge>} {x.overridesEngine && <Badge tone="warn">overrides rules</Badge>}</div>
                <div className="mt-0.5 text-ink-2">{x.reason}{x.clauseId && ` (clause ${x.clauseId}: ${x.clauseTitle})`}</div>
              </li>
            ))}
          </ol>
        </Card>
      </div>
    </>
  );
}

function FraudPanel({ f }: { f: any }) {
  const flagged = f.hardRule || f.combinedScore >= f.thresholdInForce;
  return (
    <Card title="Fraud screening" actions={<span className="text-xs text-ink-2">{f.modelVersion}</span>}>
      <div className="grid gap-6 lg:grid-cols-5">
        <div className="space-y-4 lg:col-span-2">
          <KV items={[
            ["Combined score", <span className="tabular font-semibold">{f.combinedScore.toFixed(3)} {flagged ? <Badge tone="warn">above threshold</Badge> : <Badge tone="good">below threshold</Badge>}</span>],
            ["Threshold in force", <span className="tabular">{f.thresholdInForce.toFixed(4)}</span>],
            ["Anomaly percentile", <span className="tabular">{pct(f.anomalyPercentile)}</span>],
            ["Rule score", <span className="tabular">{f.ruleScore.toFixed(3)}</span>],
          ]} />
          <div>
            <div className="mb-1.5 text-xs font-medium uppercase tracking-wide text-ink-2">Rules triggered</div>
            {f.triggeredRules.length ? (
              <ul className="space-y-1.5 text-sm">
                {f.triggeredRules.map((r: any) => (
                  <li key={r.ruleId}><Badge tone={r.hard ? "bad" : "warn"}>{r.ruleId}</Badge> <span className="text-ink-2">{r.description}</span></li>
                ))}
              </ul>
            ) : <div className="text-sm text-ink-2">None.</div>}
          </div>
          <p className="text-xs text-ink-2">The score is a screening aid: it ranks claims for review and never denies a claim by itself.</p>
        </div>
        <div className="lg:col-span-3">
          <div className="mb-1.5 text-xs font-medium uppercase tracking-wide text-ink-2">What made it unusual</div>
          <Contributions valueName="Contribution" factors={f.topFeatures.map((x: any) => ({ feature: x.feature, label: x.label, value: x.value, shap: x.contribution }))} />
        </div>
      </div>
    </Card>
  );
}

function DecisionForm({ d, onChange }: { d: any; onChange: (d: any) => void }) {
  const user = useUser();
  const c = d.claim;
  const isAdmin = user?.roles.includes("Admin");
  const mine = isAdmin || (c.state === "FraudReview" && user?.roles.includes("FraudAnalyst")) || (c.state === "SeniorReview" && user?.roles.includes("ClaimsOfficer"));
  const [decision, setDecision] = useState("APPROVED");
  const [amount, setAmount] = useState<string>(String(d.adjudication?.payableAmount ?? ""));
  const [reason, setReason] = useState("");
  const [clause, setClause] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  if (!["FraudReview", "SeniorReview"].includes(c.state)) return null;
  if (!mine) return <Card title="Review"><p className="text-sm text-ink-2">This claim is waiting in the {label(c.state)} queue, which your role does not decide.</p></Card>;

  const submit = async () => {
    setBusy(true); setError(null);
    try {
      const res = await post(`/claims/${c.id}/decision`, {
        decision, reason, clauseId: decision === "DENIED" ? clause : clause || null,
        payableAmount: decision === "PARTIALLY_APPROVED" ? Number(amount) : null,
      });
      onChange(res);
    } catch (e: any) { setError(e.message); } finally { setBusy(false); }
  };

  return (
    <Card title={`Reviewer decision — ${label(c.state)}`}>
      <div className="grid gap-4 md:grid-cols-4">
        <Field label="Decision">
          <select className={inputCls} value={decision} onChange={e => setDecision(e.target.value)}>
            <option value="APPROVED">Approve {inr(d.adjudication?.payableAmount)}</option>
            <option value="PARTIALLY_APPROVED">Approve less</option>
            <option value="DENIED">Deny</option>
          </select>
        </Field>
        {decision === "PARTIALLY_APPROVED" && (
          <Field label="Payable amount (₹)" hint={`At most ${inr(d.adjudication?.payableAmount)}`}>
            <input className={inputCls} type="number" min={1} max={d.adjudication?.payableAmount} value={amount} onChange={e => setAmount(e.target.value)} />
          </Field>
        )}
        <Field label={decision === "DENIED" ? "Policy clause (required)" : "Policy clause (optional)"}>
          <select className={inputCls} value={clause} onChange={e => setClause(e.target.value)}>
            <option value="">—</option>
            {Object.entries(CLAUSES).map(([k, v]) => <option key={k} value={k}>{k} {v}</option>)}
          </select>
        </Field>
        <div className="md:col-span-4">
          <Field label="Reason (shown to the policyholder, at least 10 characters)">
            <textarea className={inputCls} rows={2} value={reason} onChange={e => setReason(e.target.value)} />
          </Field>
        </div>
      </div>
      <div className="mt-3 flex items-center gap-3">
        <Button onClick={submit} disabled={busy} kind={decision === "DENIED" ? "danger" : "primary"}>{busy ? "Saving…" : "Record decision"}</Button>
        <ErrorBox error={error} />
      </div>
    </Card>
  );
}

const DOC_TYPES = ["CLAIM_FORM", "DISCHARGE_SUMMARY", "FINAL_BILL", "PAYMENT_RECEIPTS", "INVESTIGATION_REPORTS", "ID_PROOF", "CANCELLED_CHEQUE"];

function Upload({ claimId, missing, onDone }: { claimId: string; missing: string[]; onDone: (d: any) => void }) {
  const [docType, setDocType] = useState(missing[0] ?? DOC_TYPES[0]);
  const [file, setFile] = useState<File | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const submit = async () => {
    if (!file) return;
    setBusy(true); setError(null);
    const fd = new FormData();
    fd.append("docType", docType);
    fd.append("file", file);
    try {
      await api(`/me/claims/${claimId}/documents`, { method: "POST", body: fd });
      onDone(await api(`/me/claims/${claimId}`));
      setFile(null);
    } catch (e: any) { setError(e.message); } finally { setBusy(false); }
  };
  return (
    <div className="space-y-2 border-t border-slate-100 px-4 py-3">
      <div className="flex flex-wrap items-end gap-2">
        <Field label="Document type">
          <select className={inputCls} value={docType} onChange={e => setDocType(e.target.value)}>
            {DOC_TYPES.map(t => <option key={t} value={t}>{label(t)}</option>)}
          </select>
        </Field>
        <Field label="File (PDF, JPG or PNG, up to 10 MB)">
          <input className="text-sm" type="file" accept=".pdf,.jpg,.jpeg,.png" onChange={e => setFile(e.target.files?.[0] ?? null)} />
        </Field>
        <Button onClick={submit} disabled={!file || busy}>{busy ? "Uploading…" : "Upload"}</Button>
      </div>
      <ErrorBox error={error} />
    </div>
  );
}

/** While the claim is still being processed in the background (Received / Adjudicated), re-fetch every few seconds. */
export function usePollWhileProcessing(state: string | undefined, reload: () => void) {
  useEffect(() => {
    if (state !== "Received" && state !== "Adjudicated") return;
    const t = setInterval(reload, 3000);
    return () => clearInterval(t);
  }, [state, reload]);
}
