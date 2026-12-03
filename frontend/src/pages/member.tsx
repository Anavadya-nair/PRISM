import { useNavigate, useParams } from "react-router-dom";
import { post, put } from "../api";
import { useApi } from "../hooks";
import { ClaimDetail, usePollWhileProcessing } from "../components/ClaimDetail";
import { ClaimForm } from "../components/ClaimForm";
import { A, Badge, Button, Card, date, dateTime, Empty, ErrorBox, Grid, inr, KV, label, Loading, Page, Stat, StateBadge, Table } from "../components/ui";

/** Policy parameters in plain words for the member (staff see the raw parameters on the Policy rules page). */
function term(key: string, v: string): [string, string] {
  const n = Number(v);
  const inrv = (x: number) => "₹" + x.toLocaleString("en-IN");
  if (key.startsWith("SUBLIMIT:")) return [`Limit for ${key.slice(9)}`, `${inrv(n)} per admission`];
  switch (key) {
    case "INITIAL_WAITING_DAYS": return ["Initial waiting period", `${v} days (accidents covered from day one)`];
    case "SPECIFIC_WAITING_MONTHS": return ["Waiting period for listed diseases and procedures", `${v} months`];
    case "PED_WAITING_MONTHS": return ["Waiting period for declared pre-existing conditions", `${v} months`];
    case "MORATORIUM_MONTHS": return ["Moratorium", `After ${v} months of continuous cover, a claim cannot be refused for non-disclosure (except fraud)`];
    case "ROOM_RENT_CAP_PCT": return ["Room rent limit", n === 0 ? "No limit" : `${v}% of sum insured per day`];
    case "ICU_CAP_PCT": return ["ICU limit", n === 0 ? "No limit" : `${v}% of sum insured per day`];
    case "PROPORTIONATE_DEDUCTION": return ["Proportionate deduction if room exceeds limit", v === "true" ? "Applies" : "Does not apply"];
    case "CONSUMABLES_COVERED": return ["Consumables (gloves, masks etc.)", v === "true" ? "Covered" : "Not covered"];
    case "EXCLUDED_PACKAGES": return ["Treatments not covered", v ? v.split(";").join(", ") : "None beyond standard exclusions"];
    case "COPAY_PCT": return ["Co-payment", n === 0 ? "None" : `${v}% of every claim`];
    case "COPAY_PCT_ENTRY_AGE_61": return ["Co-payment if you joined at age 61 or over", n === 0 ? "None" : `${v}% of every claim`];
    default: return [label(key), v];
  }
}

export function Dashboard() {
  const { data: s, error } = useApi("/me/summary");
  if (error) return <Page title="My policy"><ErrorBox error={error} /></Page>;
  if (!s) return <Loading />;
  const p = s.policy;
  const usedShare = p.sumInsured ? Math.min(1, p.usedThisYear / p.sumInsured) : 0;
  return (
    <Page title={`Hello, ${s.member.name.split(" ")[0]}`} subtitle={`${p.productName} · policy ${p.policyNumber}`}>
      <Grid>
        <Stat label="Sum insured" value={inr(p.sumInsured)} hint={p.active ? "Policy active" : "Policy not active"} />
        <Stat label="Available this policy year" value={inr(p.balance)} hint={`Year started ${date(p.policyYearStart)}`} />
        <Stat label="Claims" value={s.claims.total} hint={`${s.claims.open} in progress`} />
        <Stat label="Unread messages" value={s.unreadNotifications} />
      </Grid>
      <Card title="Sum insured used this policy year">
        <div className="h-3 w-full overflow-hidden rounded bg-slate-100" role="meter" aria-valuenow={usedShare * 100} aria-valuemin={0} aria-valuemax={100} aria-label="Share of sum insured used">
          <div className="h-full rounded" style={{ width: `${usedShare * 100}%`, background: "var(--series-1)" }} />
        </div>
        <div className="tabular mt-2 text-sm text-ink-2">{inr(p.usedThisYear)} paid of {inr(p.sumInsured)} ({(usedShare * 100).toFixed(1)}%). Claims still being processed are not counted yet.</div>
      </Card>
      <div className="grid gap-5 lg:grid-cols-2">
        <Card title={`Key policy terms (rules ${p.ruleVersion})`} pad={false}>
          <Table rows={p.keyTerms} rowKey={(r: any) => r.key} columns={[
            { header: "Term", cell: (r: any) => term(r.key, r.value)[0] },
            { header: "Your policy", cell: (r: any) => term(r.key, r.value)[1] },
            { header: "Clause", cell: (r: any) => <span className="whitespace-nowrap text-ink-2">{r.clause}</span> },
          ]} />
        </Card>
        <Card title="About you">
          <KV items={[
            ["Name", s.member.name], ["Born", date(s.member.birthDate)], ["City", `${s.member.city}, ${s.member.state}`],
            ["Policy since", date(p.inceptionDate)],
            ["Declared conditions", p.declaredConditions.length ? p.declaredConditions.map((c: any) => `${c.description} (since ${date(c.onsetDate)})`).join("; ") : "None declared"],
          ]} />
        </Card>
      </div>
    </Page>
  );
}

export function Claims() {
  const { data, error } = useApi<any[]>("/me/claims");
  return (
    <Page title="My claims" actions={<A to="/me/claims/new">File a new claim</A>}>
      <ErrorBox error={error} />
      <Card pad={false}>
        {!data ? <Loading /> : (
          <Table rows={data} rowKey={r => r.id} empty="You have not made any claims." columns={[
            { header: "Claim", cell: r => <A to={`/me/claims/${r.id}`}>{r.claimNumber}</A> },
            { header: "Treatment", cell: r => r.diagnosisDescription },
            { header: "Hospital", cell: r => r.providerName },
            { header: "Admitted", cell: r => date(r.admissionDate) },
            { header: "Claimed", align: "right", cell: r => inr(r.claimedAmount) },
            { header: "Payable", align: "right", cell: r => inr(r.finalPayableAmount) },
            { header: "Status", cell: r => <StateBadge state={r.state} /> },
          ]} />
        )}
      </Card>
    </Page>
  );
}

export function ClaimView() {
  const { id } = useParams();
  const { data, error, setData, reload } = useApi(`/me/claims/${id}`);
  usePollWhileProcessing(data?.claim.state, reload);
  return (
    <Page title={data ? `Claim ${data.claim.claimNumber}` : "Claim"} subtitle={data?.claim.packageDescription}>
      <ErrorBox error={error} />
      {data ? <ClaimDetail d={data} staff={false} onChange={setData} /> : !error && <Loading />}
    </Page>
  );
}

export function NewClaim() {
  const nav = useNavigate();
  return (
    <Page title="File a reimbursement claim" subtitle="For treatment you have already paid for. Cashless claims are sent by the hospital.">
      <ClaimForm mode="member" onCreated={id => nav(`/me/claims/${id}`)} />
    </Page>
  );
}

export function Reminders() {
  const { data, error } = useApi<any[]>("/me/reminders");
  return (
    <Page title="Preventive care reminders" subtitle="Routine tests your records suggest may be due. This is general information, not medical advice: please talk to your doctor.">
      <ErrorBox error={error} />
      {!data ? <Loading /> : data.length === 0 ? <Card><Empty>No reminders right now.</Empty></Card> : data.map(r => (
        <Card key={r.id} title={`Reminder from ${date(r.reviewedAt)}`}>
          <ul className="space-y-2 text-sm">
            {r.items.map((i: any) => (
              <li key={i.ruleId} className="flex flex-wrap items-baseline gap-2">
                <span className="font-medium">{i.testName}</span>
                <span className="text-ink-2">for {i.name.toLowerCase()} — {i.lastTestDate ? `last recorded ${date(i.lastTestDate)}` : "no recent result on file"}</span>
              </li>
            ))}
          </ul>
        </Card>
      ))}
    </Page>
  );
}

export function Notifications() {
  const { data, error, reload } = useApi<any[]>("/me/notifications");
  const read = async (id: number) => { await post(`/me/notifications/${id}/read`); reload(); };
  return (
    <Page title="Notifications">
      <ErrorBox error={error} />
      <Card pad={false}>
        {!data ? <Loading /> : data.length === 0 ? <Empty>No notifications.</Empty> : (
          <ul className="divide-y divide-slate-100">
            {data.map(n => (
              <li key={n.id} className={`flex items-start justify-between gap-4 px-4 py-3 ${n.readAt ? "" : "bg-brand-50/40"}`}>
                <div className="text-sm">
                  <div className="font-medium">{!n.readAt && <Badge tone="info">new</Badge>} {n.title}</div>
                  <div className="mt-0.5 text-ink-2">{n.body}</div>
                  <div className="mt-0.5 text-xs text-ink-2">{dateTime(n.createdAt)}{n.link && <> · <A to={n.link.startsWith("/claims/") ? `/me${n.link}` : n.link === "/reminders" ? "/me/reminders" : n.link}>Open</A></>}</div>
                </div>
                {!n.readAt && <Button small kind="secondary" onClick={() => read(n.id)}>Mark read</Button>}
              </li>
            ))}
          </ul>
        )}
      </Card>
    </Page>
  );
}

export function Consents() {
  const { data, error, reload } = useApi<any[]>("/me/consents");
  const outreach = data?.find(c => c.purpose === "PREVENTIVE_OUTREACH");
  const set = async (granted: boolean) => { await put("/me/consents/PREVENTIVE_OUTREACH", { granted }); reload(); };
  return (
    <Page title="Consents" subtitle="How PRISM may use your information.">
      <ErrorBox error={error} />
      {!data ? <Loading /> : (
        <>
          <Card title="Claims processing">
            <p className="text-sm text-ink-2">Your claims are checked against your policy terms and screened for errors and duplicate billing. This is part of your policy contract.
              Your health-risk information is never used to decide claims, premiums or renewals.</p>
          </Card>
          <Card title="Preventive care reminders" actions={outreach?.granted ? <Badge tone="good">On</Badge> : <Badge>Off</Badge>}>
            <p className="text-sm text-ink-2">If you agree, a care team member may review your records and send you reminders about routine tests that look overdue
              (for example HbA1c for diabetes). You can switch this off at any time; pending reminders are withdrawn straight away.</p>
            <div className="mt-3 flex items-center gap-3">
              {outreach?.granted ? <Button kind="secondary" onClick={() => set(false)}>Withdraw consent</Button> : <Button onClick={() => set(true)}>Give consent</Button>}
              {outreach && <span className="text-xs text-ink-2">Last changed {dateTime(outreach.recordedAt)} via {outreach.source}</span>}
            </div>
          </Card>
        </>
      )}
    </Page>
  );
}
