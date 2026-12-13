import { useMemo, useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "react-router-dom";
import { newIdempotencyKey, staff } from "../api/client";
import type { Cro } from "../api/types";
import { ErrorBox } from "../components/ui";

export default function GrantTrial() {
  const qc = useQueryClient();
  // One key per form instance: double clicks and retries can't create two trials.
  const [key, setKey] = useState(newIdempotencyKey);
  const [form, setForm] = useState({ studentName: "", parentName: "", parentPhone: "", parentEmail: "", studentPhone: "", croId: "", trialDays: 7 });
  const [result, setResult] = useState<{ studentId: string; created: boolean; duplicate: boolean; message: string } | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const cros = useQuery({ queryKey: ["cros"], queryFn: () => staff.get<Cro[]>("/api/v1/admin/cros") });

  const valid = useMemo(() => form.studentName && form.parentName && form.parentPhone && form.parentEmail, [form]);

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const r = await staff.post<typeof result>(
        "/api/v1/admin/trials",
        { ...form, croId: form.croId || null, studentPhone: form.studentPhone || null },
        { "Idempotency-Key": key },
      );
      setResult(r);
      qc.invalidateQueries();
    } catch (err) {
      setError(err);
    } finally {
      setBusy(false);
    }
  }

  const set = (k: keyof typeof form) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => setForm({ ...form, [k]: e.target.value });

  return (
    <div className="stack" style={{ maxWidth: 760 }}>
      <div>
        <h1>Grant a trial</h1>
        <div className="muted">A trial enters the same pipeline as a payment: form link to the parent, CRO alert, reminders.</div>
      </div>
      <form className="card stack" onSubmit={submit}>
        <ErrorBox error={error} />
        {result && (
          <div className={`alert ${result.duplicate ? "warn" : "good"}`}>
            {result.message} <Link to={`/admin/students/${result.studentId}`}>Open student →</Link>
          </div>
        )}
        <div className="form-grid">
          <label>Student name<input value={form.studentName} onChange={set("studentName")} required /></label>
          <label>Student phone (optional)<input value={form.studentPhone} onChange={set("studentPhone")} placeholder="98xxxxxxxx" /></label>
          <label>Parent name<input value={form.parentName} onChange={set("parentName")} required /></label>
          <label>Parent phone<input value={form.parentPhone} onChange={set("parentPhone")} placeholder="98xxxxxxxx" required /></label>
          <label>Parent email<input type="email" value={form.parentEmail} onChange={set("parentEmail")} required /></label>
          <label>
            CRO
            <select value={form.croId} onChange={set("croId")}>
              <option value="">Auto-assign (least busy)</option>
              {cros.data?.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
            </select>
          </label>
        </div>
        <div className="row">
          <button disabled={!valid || busy}>{busy ? "Granting…" : "Grant trial"}</button>
          {result && (
            <button type="button" className="secondary" onClick={() => {
              setResult(null);
              setKey(newIdempotencyKey());
              setForm({ studentName: "", parentName: "", parentPhone: "", parentEmail: "", studentPhone: "", croId: "", trialDays: 7 });
            }}>Grant another</button>
          )}
        </div>
        <p className="muted small">
          Tip: clicking "Grant trial" twice returns the same student; the Idempotency-Key for this form is <code>{key.slice(0, 8)}…</code>.
          Use a phone starting with +91000 or an email containing "bounce" to demo failures.
        </p>
      </form>
    </div>
  );
}
