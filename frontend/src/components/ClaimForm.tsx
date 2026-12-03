import { useMemo, useState } from "react";
import { post } from "../api";
import { useApi } from "../hooks";
import { Button, Card, ErrorBox, Field, inputCls, inr, label, Loading } from "./ui";

interface Line { category: string; description: string; quantity: number; unitPrice: number }

const today = () => new Date().toISOString().slice(0, 10);
const newKey = () => (crypto.randomUUID ? crypto.randomUUID() : `${Date.now()}-${Math.random()}`);

/**
 * Claim entry form. Policyholders file reimbursement claims for themselves; claims officers key in cashless
 * claims for a hospital (intake), naming the member and the documents already received.
 * The idempotency key is fixed per form, so a double-click or a retried request cannot create a second claim.
 */
export function ClaimForm({ mode, onCreated }: { mode: "member" | "intake"; onCreated: (id: string) => void }) {
  const { data: form, error: loadError } = useApi("/reference/claim-form");
  const [key] = useState(newKey);
  const [memberId, setMemberId] = useState("");
  const [providerId, setProviderId] = useState("");
  const [packageCode, setPackageCode] = useState("");
  const [diagnosisCode, setDiagnosisCode] = useState("");
  const [diagnosisDescription, setDiagnosisDescription] = useState("");
  const [admissionDate, setAdmission] = useState(today());
  const [dischargeDate, setDischarge] = useState(today());
  const [roomCategory, setRoom] = useState("GENERAL");
  const [isAccident, setAccident] = useState(false);
  const [lines, setLines] = useState<Line[]>([{ category: "ROOM_RENT", description: "Room rent", quantity: 1, unitPrice: 1500 }]);
  const [docs, setDocs] = useState<string[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const pkg = useMemo(() => form?.packages.find((p: any) => p.code === packageCode), [form, packageCode]);
  const total = lines.reduce((s, l) => s + l.quantity * l.unitPrice, 0);
  if (loadError) return <ErrorBox error={loadError} />;
  if (!form) return <Loading />;
  const claimType = mode === "intake" ? "CASHLESS" : "REIMBURSEMENT";

  const setLine = (i: number, patch: Partial<Line>) => setLines(ls => ls.map((l, j) => (j === i ? { ...l, ...patch } : l)));

  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true); setError(null);
    try {
      const res = await post(mode === "intake" ? "/claims/intake" : "/me/claims", {
        idempotencyKey: key, memberId: mode === "intake" ? memberId.trim() : null, providerId, claimType, admissionDate, dischargeDate,
        packageCode, diagnosisCode, diagnosisDescription, isAccident, roomCategory,
        items: lines.map(l => ({ ...l, quantity: Number(l.quantity), unitPrice: Number(l.unitPrice) })),
        documentsDeclared: mode === "intake" ? docs : [], priorConditions: [],
      });
      onCreated(res.id);
    } catch (err: any) { setError(err.message); } finally { setBusy(false); }
  };

  return (
    <form onSubmit={submit} className="space-y-5">
      <Card title="Admission">
        <div className="grid gap-4 md:grid-cols-3">
          {mode === "intake" && (
            <Field label="Member ID" hint="As printed on the member's health card">
              <input className={inputCls} value={memberId} onChange={e => setMemberId(e.target.value)} required />
            </Field>
          )}
          <Field label="Hospital">
            <select className={inputCls} value={providerId} onChange={e => setProviderId(e.target.value)} required>
              <option value="">Choose…</option>
              {form.providers.map((p: any) => <option key={p.id} value={p.id}>{p.city} — {p.name}{p.network ? " (network)" : ""}</option>)}
            </select>
          </Field>
          <Field label="Treatment package">
            <select className={inputCls} value={packageCode} onChange={e => {
              const p = form.packages.find((x: any) => x.code === e.target.value);
              setPackageCode(e.target.value);
              if (p) { setDiagnosisCode(p.allowedDiagnoses[0] ?? ""); setAccident(p.isAccident); if (p.kind === "DAYCARE") setRoom("DAYCARE"); }
            }} required>
              <option value="">Choose…</option>
              {form.packages.map((p: any) => <option key={p.code} value={p.code}>{p.specialty} — {p.description}</option>)}
            </select>
          </Field>
          <Field label="Diagnosis code (ICD-10)" hint={pkg ? `Expected for this package: ${pkg.allowedDiagnoses.join(", ")}` : undefined}>
            <input className={inputCls} value={diagnosisCode} onChange={e => setDiagnosisCode(e.target.value)} required />
          </Field>
          <Field label="Diagnosis description">
            <input className={inputCls} value={diagnosisDescription} onChange={e => setDiagnosisDescription(e.target.value)} />
          </Field>
          <Field label="Room category">
            <select className={inputCls} value={roomCategory} onChange={e => setRoom(e.target.value)}>
              {form.roomCategories.map((r: string) => <option key={r} value={r}>{label(r)}</option>)}
            </select>
          </Field>
          <Field label="Admitted on"><input className={inputCls} type="date" max={today()} value={admissionDate} onChange={e => setAdmission(e.target.value)} required /></Field>
          <Field label="Discharged on"><input className={inputCls} type="date" min={admissionDate} value={dischargeDate} onChange={e => setDischarge(e.target.value)} required /></Field>
          <label className="flex items-center gap-2 self-end pb-2 text-sm">
            <input type="checkbox" checked={isAccident} onChange={e => setAccident(e.target.checked)} /> Admission was due to an accident
          </label>
        </div>
      </Card>

      <Card title="Itemised bill" actions={<span className="tabular text-sm font-medium">Total {inr(total)}</span>}>
        <div className="space-y-2">
          {lines.map((l, i) => (
            <div key={i} className="grid grid-cols-12 gap-2">
              <select aria-label="Category" className={`${inputCls} col-span-3`} value={l.category} onChange={e => setLine(i, { category: e.target.value })}>
                {form.itemCategories.map((c: string) => <option key={c} value={c}>{label(c)}</option>)}
              </select>
              <input aria-label="Description" className={`${inputCls} col-span-4`} placeholder="Description" value={l.description} onChange={e => setLine(i, { description: e.target.value })} />
              <input aria-label="Quantity" className={`${inputCls} col-span-1`} type="number" min={0.01} step="any" value={l.quantity} onChange={e => setLine(i, { quantity: Number(e.target.value) })} />
              <input aria-label="Unit price" className={`${inputCls} col-span-2`} type="number" min={0.01} step="any" value={l.unitPrice} onChange={e => setLine(i, { unitPrice: Number(e.target.value) })} />
              <div className="tabular col-span-1 self-center text-right text-sm">{inr(l.quantity * l.unitPrice)}</div>
              <button type="button" className="col-span-1 text-xs text-ink-2 hover:text-red-700 disabled:opacity-30" disabled={lines.length === 1}
                onClick={() => setLines(ls => ls.filter((_, j) => j !== i))}>Remove</button>
            </div>
          ))}
          <Button kind="secondary" small onClick={() => setLines(ls => [...ls, { category: "PHARMACY", description: "", quantity: 1, unitPrice: 0 }])}>Add line</Button>
        </div>
      </Card>

      {mode === "intake" ? (
        <Card title="Documents received from the hospital">
          <div className="flex flex-wrap gap-x-5 gap-y-2 text-sm">
            {form.requiredDocuments.CASHLESS.map((d: string) => (
              <label key={d} className="flex items-center gap-1.5">
                <input type="checkbox" checked={docs.includes(d)} onChange={e => setDocs(x => (e.target.checked ? [...x, d] : x.filter(y => y !== d)))} /> {label(d)}
              </label>
            ))}
          </div>
        </Card>
      ) : (
        <p className="text-sm text-ink-2">After submitting, upload your documents on the claim page: {form.requiredDocuments.REIMBURSEMENT.map(label).join(", ")}.</p>
      )}

      <div className="flex items-center gap-3">
        <Button type="submit" disabled={busy}>{busy ? "Submitting…" : "Submit claim"}</Button>
        <ErrorBox error={error} />
      </div>
    </form>
  );
}
