import { useEffect, useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { staff } from "../api/client";
import type { FlowContent, FlowDefinition, FlowQuestion } from "../api/types";
import { ErrorBox, Loading, Pill } from "../components/ui";

interface DraftResponse { editVersion: number; definition: FlowDefinition }
interface SimResult {
  path: { key: string; text: string; answer: unknown; error: string | null }[];
  next: { key: string; text: string; type: string; options: string[] | null } | null;
  complete: boolean;
  visibleContent: string[];
}

/** Question tree editor. Conditions are JSON, e.g. {"eq": ["competitive_exam", "yes"]}. */
export default function FlowEditor() {
  const qc = useQueryClient();
  const draft = useQuery({ queryKey: ["flow-draft"], queryFn: () => staff.get<DraftResponse>("/api/v1/admin/onboarding-flows/draft") });
  const versions = useQuery({ queryKey: ["flow-versions"], queryFn: () => staff.get<{ version: number; status: string; publishedAt: string | null }[]>("/api/v1/admin/onboarding-flows") });
  const [flow, setFlow] = useState<FlowDefinition | null>(null);
  const [conditionText, setConditionText] = useState<Record<string, string>>({});
  const [errors, setErrors] = useState<string[]>([]);
  const [apiError, setApiError] = useState<unknown>(null);
  const [notice, setNotice] = useState<string | null>(null);

  useEffect(() => {
    if (draft.data) {
      setFlow(draft.data.definition);
      const ct: Record<string, string> = {};
      draft.data.definition.questions.forEach((q, i) => (ct[`q${i}`] = q.showIf ? JSON.stringify(q.showIf) : ""));
      draft.data.definition.content.forEach((c, i) => (ct[`c${i}`] = c.showIf ? JSON.stringify(c.showIf) : ""));
      setConditionText(ct);
    }
  }, [draft.data]);

  if (!flow || !draft.data) return <Loading />;

  /** Parses condition text boxes into the definition. Returns null if any JSON is invalid. */
  function built(): FlowDefinition | null {
    const bad: string[] = [];
    const parse = (id: string, label: string) => {
      const t = (conditionText[id] ?? "").trim();
      if (!t) return null;
      try { return JSON.parse(t); } catch { bad.push(`${label}: condition is not valid JSON.`); return null; }
    };
    const def: FlowDefinition = {
      questions: flow!.questions.map((q, i) => ({ ...q, showIf: parse(`q${i}`, q.key) })),
      content: flow!.content.map((c, i) => ({ ...c, showIf: parse(`c${i}`, `content:${c.key}`) })),
    };
    setErrors(bad);
    return bad.length ? null : def;
  }

  async function run(label: string, fn: (def: FlowDefinition) => Promise<void>) {
    setApiError(null);
    setNotice(null);
    const def = built();
    if (!def) return;
    try { await fn(def); } catch (e) { setApiError(e); }
    void label;
  }

  const validate = () => run("validate", async (def) => {
    const r = await staff.post<{ valid: boolean; errors: string[] }>("/api/v1/admin/onboarding-flows/draft/validate", def);
    setErrors(r.errors);
    if (r.valid) setNotice("No errors. Safe to publish.");
  });
  const save = () => run("save", async (def) => {
    const r = await staff.put<{ editVersion: number; errors: string[] }>("/api/v1/admin/onboarding-flows/draft", { editVersion: draft.data!.editVersion, definition: def });
    setErrors(r.errors);
    setNotice(r.errors.length ? "Draft saved, but it has errors and can't be published yet." : "Draft saved.");
    await qc.invalidateQueries({ queryKey: ["flow-draft"] });
  });
  const publish = () => run("publish", async (def) => {
    await staff.put("/api/v1/admin/onboarding-flows/draft", { editVersion: draft.data!.editVersion, definition: def });
    const r = await staff.post<{ version: number }>("/api/v1/admin/onboarding-flows/draft/publish");
    setNotice(`Published version ${r.version}. New students get it; students mid-way keep their version.`);
    await qc.invalidateQueries({ queryKey: ["flow-draft"] });
    await qc.invalidateQueries({ queryKey: ["flow-versions"] });
  });

  const updateQ = (i: number, patch: Partial<FlowQuestion>) => setFlow({ ...flow, questions: flow.questions.map((q, j) => (j === i ? { ...q, ...patch } : q)) });
  const updateC = (i: number, patch: Partial<FlowContent>) => setFlow({ ...flow, content: flow.content.map((c, j) => (j === i ? { ...c, ...patch } : c)) });
  const published = versions.data?.find((v) => v.status === "Published");

  return (
    <div className="stack">
      <div className="page-head">
        <div>
          <h1>Onboarding question flow</h1>
          <div className="muted">
            Rules decide which question comes next. A condition may only use earlier answers, so nothing can contradict what a student already said.
            {published && <> Live: <Pill tone="good">v{published.version}</Pill></>}
          </div>
        </div>
        <div className="row">
          <button className="secondary" onClick={validate}>Validate</button>
          <button className="secondary" onClick={save}>Save draft</button>
          <button onClick={publish}>Publish</button>
        </div>
      </div>
      <ErrorBox error={apiError} />
      {notice && <div className="alert good">{notice}</div>}
      {errors.length > 0 && <div className="alert bad"><strong>Fix before publishing:</strong><ul>{errors.map((e) => <li key={e}>{e}</li>)}</ul></div>}

      <div className="grid" style={{ gridTemplateColumns: "minmax(0, 1fr) 360px", alignItems: "start" }}>
        <div className="stack">
          {[...flow.questions.map((q, i) => ({ q, i }))].sort((a, b) => a.q.order - b.q.order).map(({ q, i }) => (
            <div key={i} className="card stack">
              <div className="form-grid" style={{ gridTemplateColumns: "80px 1fr 120px" }}>
                <label>Order<input type="number" value={q.order} onChange={(e) => updateQ(i, { order: Number(e.target.value) })} /></label>
                <label>Key<input value={q.key} onChange={(e) => updateQ(i, { key: e.target.value.trim() })} /></label>
                <label>Type
                  <select value={q.type} onChange={(e) => updateQ(i, { type: e.target.value as FlowQuestion["type"] })}>
                    <option value="single">single choice</option>
                    <option value="multi">multi choice</option>
                    <option value="number">number</option>
                    <option value="text">text</option>
                  </select>
                </label>
              </div>
              <label>Question<input value={q.text} onChange={(e) => updateQ(i, { text: e.target.value })} /></label>
              {(q.type === "single" || q.type === "multi") && (
                <label>Options (comma-separated)
                  <input value={(q.options ?? []).join(", ")} onChange={(e) => updateQ(i, { options: e.target.value.split(",").map((o) => o.trim()).filter(Boolean) })} />
                </label>
              )}
              <label>Show only if (JSON condition, empty = always)
                <input className="mono" value={conditionText[`q${i}`] ?? ""} placeholder='{"eq": ["competitive_exam", "yes"]}' onChange={(e) => setConditionText({ ...conditionText, [`q${i}`]: e.target.value })} />
              </label>
              <div className="row">
                <button className="ghost small" onClick={() => setFlow({ ...flow, questions: flow.questions.filter((_, j) => j !== i) })}>Remove question</button>
              </div>
            </div>
          ))}
          <button className="secondary" onClick={() => setFlow({ ...flow, questions: [...flow.questions, { key: `question_${flow.questions.length + 1}`, text: "", type: "single", options: ["yes", "no"], order: Math.max(0, ...flow.questions.map((q) => q.order)) + 10 }] })}>
            + Add question
          </button>

          <h2 style={{ marginTop: 12 }}>Content cards</h2>
          {flow.content.map((c, i) => (
            <div key={i} className="card stack">
              <div className="form-grid">
                <label>Key<input value={c.key} onChange={(e) => updateC(i, { key: e.target.value.trim() })} /></label>
                <label>Title<input value={c.title} onChange={(e) => updateC(i, { title: e.target.value })} /></label>
              </div>
              <label>Body<input value={c.body} onChange={(e) => updateC(i, { body: e.target.value })} /></label>
              <label>Show only if<input className="mono" value={conditionText[`c${i}`] ?? ""} onChange={(e) => setConditionText({ ...conditionText, [`c${i}`]: e.target.value })} /></label>
            </div>
          ))}
          <div className="card small muted">
            Operators: <code>eq</code>, <code>neq</code>, <code>in</code>, <code>gte</code>, <code>lte</code> take <code>[questionKey, value]</code>;
            <code> answered</code> takes a key; <code>all</code>/<code>any</code> take a list; <code>not</code> takes one condition.
            Example: <code>{'{"all":[{"eq":["competitive_exam","yes"]},{"in":["which_exam",["JEE","NEET"]]}]}'}</code>
          </div>
        </div>

        <Simulator build={built} />
      </div>
    </div>
  );
}

function Simulator({ build }: { build: () => FlowDefinition | null }) {
  const [answers, setAnswers] = useState<Record<string, unknown>>({});
  const [result, setResult] = useState<SimResult | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [text, setText] = useState("");
  const [multi, setMulti] = useState<string[]>([]);

  async function simulate(next: Record<string, unknown>) {
    const def = build();
    if (!def) return;
    setError(null);
    try {
      setResult(await staff.post<SimResult>("/api/v1/admin/onboarding-flows/draft/simulate", { answers: next, definition: def }));
      setAnswers(next);
    } catch (e) {
      setError(e);
    }
  }

  useEffect(() => { void simulate({}); /* eslint-disable-line react-hooks/exhaustive-deps */ }, []);

  const n = result?.next;
  return (
    <div className="card stack" style={{ position: "sticky", top: 16 }}>
      <div className="row between">
        <h2>Try the flow</h2>
        <button className="ghost small" onClick={() => simulate({})}>Restart</button>
      </div>
      <ErrorBox error={error} />
      {result?.path.map((p) => (
        <div key={p.key} className="small">
          <span className="muted">{p.text}</span> → <strong>{Array.isArray(p.answer) ? p.answer.join(", ") : String(p.answer)}</strong>
        </div>
      ))}
      {n ? (
        <div className="stack">
          <strong>{n.text}</strong>
          {n.type === "single" && n.options?.map((o) => (
            <button key={o} className="option" onClick={() => simulate({ ...answers, [n.key]: o })}>{o}</button>
          ))}
          {n.type === "multi" && (
            <>
              {n.options?.map((o) => (
                <button key={o} className={`option ${multi.includes(o) ? "on" : ""}`} onClick={() => setMulti(multi.includes(o) ? multi.filter((x) => x !== o) : [...multi, o])}>{o}</button>
              ))}
              <button disabled={!multi.length} onClick={() => { void simulate({ ...answers, [n.key]: multi }); setMulti([]); }}>Next</button>
            </>
          )}
          {(n.type === "text" || n.type === "number") && (
            <div className="row">
              <input value={text} onChange={(e) => setText(e.target.value)} type={n.type === "number" ? "number" : "text"} />
              <button disabled={!text} onClick={() => { void simulate({ ...answers, [n.key]: n.type === "number" ? Number(text) : text }); setText(""); }}>Next</button>
            </div>
          )}
        </div>
      ) : result?.complete ? (
        <div className="alert good">Flow complete.</div>
      ) : null}
      {result && result.visibleContent.length > 0 && (
        <div className="small">Cards shown: {result.visibleContent.map((c) => <Pill key={c} tone="accent">{c}</Pill>)}</div>
      )}
    </div>
  );
}
