// Chart building blocks. Colours come from the dataviz reference palette via CSS roles (see index.css):
// categorical slots in fixed order (blue, orange, aqua), a one-hue blue ramp for ordered tiers,
// and a blue <-> red diverging pair for signed contributions. Every chart has a hover tooltip;
// charts with two or more series carry a legend.
import {
  Bar, BarChart, CartesianGrid, Cell, Legend, Line, LineChart, ReferenceLine, ResponsiveContainer, Tooltip, XAxis, YAxis,
} from "recharts";

export const SERIES = ["var(--series-1)", "var(--series-2)", "var(--series-3)"];
/** Ordinal ramp for Low < Medium < High (lightest step still clears 2:1 on white). */
export const TIERS = ["var(--seq-250)", "var(--seq-450)", "var(--seq-650)"];
export const DIVERGING = { up: "#d03b3b", down: "#257de0" };

const axis = { stroke: "var(--axis)", fontSize: 11, tickLine: false, axisLine: { stroke: "var(--grid)" } } as const;

function TooltipBox({ active, payload, label, fmt, labelFmt }: any) {
  if (!active || !payload?.length) return null;
  return (
    <div className="rounded-md border border-slate-200 bg-white px-2.5 py-1.5 text-xs shadow-sm">
      {label != null && <div className="mb-0.5 font-medium text-ink">{labelFmt ? labelFmt(label) : label}</div>}
      {payload.map((p: any) => (
        <div key={p.dataKey} className="flex items-center gap-1.5 text-ink">
          <span className="inline-block h-2 w-2 rounded-sm" style={{ background: p.payload?.fill ?? p.color }} />
          <span className="text-ink-2">{p.name}</span>
          <span className="tabular ml-auto pl-3 font-medium">{fmt ? fmt(p.value) : Number(p.value).toLocaleString("en-IN")}</span>
        </div>
      ))}
    </div>
  );
}

/** Single-series vertical bars (e.g. a histogram). Optional reference line (e.g. the fraud threshold). */
export function Bars({ data, x, y, name, height = 220, refX, refLabel, fmt, color = SERIES[0] }: {
  data: any[]; x: string; y: string; name: string; height?: number; refX?: string | number; refLabel?: string; fmt?: (v: number) => string; color?: string;
}) {
  return (
    <ResponsiveContainer width="100%" height={height}>
      <BarChart data={data} margin={{ top: 16, right: 8, left: -8, bottom: 0 }} barCategoryGap={2}>
        <CartesianGrid vertical={false} stroke="var(--grid)" />
        <XAxis dataKey={x} {...axis} interval="preserveStartEnd" />
        <YAxis {...axis} allowDecimals={false} />
        <Tooltip content={<TooltipBox fmt={fmt} />} cursor={{ fill: "rgba(37,125,224,0.08)" }} />
        {refX != null && <ReferenceLine x={refX} stroke="var(--status-critical)" strokeDasharray="4 3" label={{ value: refLabel, position: "top", fontSize: 11, fill: "var(--axis)" }} />}
        <Bar dataKey={y} name={name} fill={color} radius={[4, 4, 0, 0]} />
      </BarChart>
    </ResponsiveContainer>
  );
}

/** Single-series horizontal bars with category labels on the left. */
export function HBars({ data, cat, y, name, height, fmt, colorOf, labelWidth = 150 }: {
  data: any[]; cat: string; y: string; name: string; height?: number; fmt?: (v: number) => string; colorOf?: (row: any) => string; labelWidth?: number;
}) {
  return (
    <ResponsiveContainer width="100%" height={height ?? Math.max(120, data.length * 30 + 30)}>
      <BarChart data={data} layout="vertical" margin={{ top: 4, right: 32, left: 8, bottom: 0 }} barCategoryGap={4}>
        <CartesianGrid horizontal={false} stroke="var(--grid)" />
        <XAxis type="number" {...axis} tickFormatter={fmt} />
        <YAxis type="category" dataKey={cat} {...axis} width={labelWidth} />
        <Tooltip content={<TooltipBox fmt={fmt} />} cursor={{ fill: "rgba(37,125,224,0.08)" }} />
        <Bar dataKey={y} name={name} fill={SERIES[0]} radius={[0, 4, 4, 0]} label={{ position: "right", fontSize: 11, fill: "var(--axis)", formatter: (v: any) => (fmt ? fmt(v) : v) }}>
          {colorOf && data.map((r, i) => <Cell key={i} fill={colorOf(r)} />)}
        </Bar>
      </BarChart>
    </ResponsiveContainer>
  );
}

/** Stacked vertical bars for ordered tiers (Low/Medium/High) — ramp colours, legend always shown. */
export function StackedTiers({ data, x, keys, names, height = 240 }: { data: any[]; x: string; keys: string[]; names: string[]; height?: number }) {
  return (
    <ResponsiveContainer width="100%" height={height}>
      <BarChart data={data} margin={{ top: 8, right: 8, left: -8, bottom: 0 }} barCategoryGap="25%">
        <CartesianGrid vertical={false} stroke="var(--grid)" />
        <XAxis dataKey={x} {...axis} />
        <YAxis {...axis} allowDecimals={false} />
        <Tooltip content={<TooltipBox />} cursor={{ fill: "rgba(37,125,224,0.08)" }} />
        <Legend formatter={legendText} itemSorter={null} iconType="square" iconSize={10} wrapperStyle={{ fontSize: 12, color: "var(--axis)" }} />
        {keys.map((k, i) => (
          <Bar key={k} dataKey={k} name={names[i]} stackId="s" fill={TIERS[i]} stroke="#fff" strokeWidth={2}
            radius={i === keys.length - 1 ? [4, 4, 0, 0] : [0, 0, 0, 0]} />
        ))}
      </BarChart>
    </ResponsiveContainer>
  );
}

/** SHAP-style signed contributions: red raises the score, blue lowers it. */
export function Contributions({ factors, valueName = "Contribution (log-odds)" }: { factors: { label?: string; feature: string; value?: number | null; shap: number }[]; valueName?: string }) {
  const data = factors.map(f => ({ name: `${f.label ?? f.feature}${f.value != null ? ` = ${round(f.value)}` : ""}`, shap: f.shap }));
  return (
    <div>
      <ResponsiveContainer width="100%" height={Math.max(120, data.length * 28 + 20)}>
        <BarChart data={data} layout="vertical" margin={{ top: 4, right: 24, left: 8, bottom: 0 }} barCategoryGap={4}>
          <CartesianGrid horizontal={false} stroke="var(--grid)" />
          <XAxis type="number" {...axis} tickFormatter={v => v.toFixed(2)} />
          <YAxis type="category" dataKey="name" {...axis} width={210} />
          <ReferenceLine x={0} stroke="var(--axis)" />
          <Tooltip content={<TooltipBox fmt={(v: number) => (v > 0 ? "+" : "") + v.toFixed(3)} />} cursor={{ fill: "rgba(37,125,224,0.08)" }} />
          <Bar dataKey="shap" name={valueName} radius={4}>
            {data.map((d, i) => <Cell key={i} fill={d.shap >= 0 ? DIVERGING.up : DIVERGING.down} />)}
          </Bar>
        </BarChart>
      </ResponsiveContainer>
      <div className="mt-1 flex gap-4 text-xs text-ink-2">
        <span className="flex items-center gap-1.5"><span className="inline-block h-2.5 w-2.5 rounded-sm" style={{ background: DIVERGING.up }} />Raises the score</span>
        <span className="flex items-center gap-1.5"><span className="inline-block h-2.5 w-2.5 rounded-sm" style={{ background: DIVERGING.down }} />Lowers the score</span>
      </div>
    </div>
  );
}

const round = (v: number) => (Number.isInteger(v) ? v : Number(v).toFixed(2));

/** Reliability diagram: mean predicted probability vs observed rate per decile, against the perfect-calibration diagonal. */
export function Calibration({ points }: { points: { mean_predicted: number; observed_rate: number; n: number }[] }) {
  const max = Math.min(1, Math.ceil(Math.max(...points.map(p => Math.max(p.mean_predicted, p.observed_rate))) * 10) / 10 + 0.05);
  const data = points.map(p => ({ x: p.mean_predicted, observed: p.observed_rate, ideal: p.mean_predicted }));
  return (
    <ResponsiveContainer width="100%" height={260}>
      <LineChart data={data} margin={{ top: 8, right: 16, left: -8, bottom: 8 }}>
        <CartesianGrid stroke="var(--grid)" />
        <XAxis type="number" dataKey="x" domain={[0, max]} {...axis} tickFormatter={v => `${Math.round(v * 100)}%`}
          label={{ value: "Predicted", position: "insideBottom", offset: -4, fontSize: 11, fill: "var(--axis)" }} />
        <YAxis type="number" domain={[0, max]} {...axis} tickFormatter={v => `${Math.round(v * 100)}%`} />
        <Tooltip content={<TooltipBox fmt={(v: number) => `${(v * 100).toFixed(1)}%`} labelFmt={(v: number) => `Predicted ${(v * 100).toFixed(1)}%`} />} />
        <Legend formatter={legendText} itemSorter={null} iconType="plainline" wrapperStyle={{ fontSize: 12, color: "var(--axis)" }} verticalAlign="top" />
        <Line dataKey="ideal" name="Perfect calibration" stroke="var(--axis)" strokeDasharray="4 3" strokeWidth={1.5} dot={false} isAnimationActive={false} />
        <Line dataKey="observed" name="Observed rate (test set)" stroke={SERIES[0]} strokeWidth={2} dot={{ r: 4, stroke: "#fff", strokeWidth: 2, fill: SERIES[0] }} isAnimationActive={false} />
      </LineChart>
    </ResponsiveContainer>
  );
}

const legendText = (v: string) => <span style={{ color: "var(--axis)" }}>{v}</span>;
