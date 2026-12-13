import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "react-router-dom";
import { api, staff } from "../api/client";
import type { ClockInfo } from "../api/types";
import { ist } from "../lib/format";
import { ErrorBox, Pill } from "../components/ui";

type Mode = "None" | "Transient" | "Permanent";

export default function DevTools() {
  const qc = useQueryClient();
  const clock = useQuery({ queryKey: ["clock"], queryFn: () => api<ClockInfo>("/api/v1/dev/clock"), refetchInterval: 3000 });
  const providers = useQuery({ queryKey: ["providers"], queryFn: () => staff.get<Record<string, Mode>>("/api/v1/dev/providers") });
  const [setTo, setSetTo] = useState("");
  const [lastRun, setLastRun] = useState<{ simulatedUtc: string; steps: { at: string; actions: number }[] } | null>(null);
  const [payment, setPayment] = useState({ studentName: "Aarav Gupta", parentName: "Neha Gupta", parentPhone: "9876543210", parentEmail: "neha.gupta@example.com", studentPhone: "9811122233", duplicateCount: 3 });
  const [paymentResult, setPaymentResult] = useState<unknown>(null);

  const time = useMutation({
    mutationFn: (fn: () => Promise<typeof lastRun>) => fn(),
    onSuccess: (r) => { setLastRun(r); qc.invalidateQueries(); },
  });
  const pay = useMutation({
    mutationFn: () => staff.post("/api/v1/dev/payments/simulate", payment),
    onSuccess: (r) => { setPaymentResult(r); qc.invalidateQueries(); },
  });
  const mode = useMutation({
    mutationFn: ({ channel, m }: { channel: string; m: Mode }) => staff.put(`/api/v1/dev/providers/${channel}/failure-mode`, { mode: m }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["providers"] }),
  });

  const advance = (minutes: number) => time.mutate(() => staff.post("/api/v1/dev/clock/advance", { minutes }));

  return (
    <div className="stack" style={{ maxWidth: 1000 }}>
      <div>
        <h1>Demo tools</h1>
        <div className="muted">Fast-forward time, simulate payments and break providers on purpose. Only available in demo mode.</div>
      </div>

      <div className="card stack">
        <h2>Time machine</h2>
        <div className="row">
          <span>Simulated IST: <strong>{clock.data?.simulatedIst.replace("T", " ").slice(0, 16)}</strong></span>
          {clock.data && <Pill tone={clock.data.inSendWindow ? "good" : "warn"}>{clock.data.inSendWindow ? "inside send window" : "quiet hours"}</Pill>}
        </div>
        <div className="row">
          {[[60, "+1 h"], [240, "+4 h"], [480, "+8 h"], [720, "+12 h"], [1440, "+1 day"]].map(([m, label]) => (
            <button key={label} className="secondary" disabled={time.isPending} onClick={() => advance(m as number)}>{label}</button>
          ))}
        </div>
        <div className="row">
          <input type="datetime-local" value={setTo} onChange={(e) => setSetTo(e.target.value)} />
          <button className="secondary" disabled={!setTo || time.isPending} onClick={() => time.mutate(() => staff.post("/api/v1/dev/clock/set", { istDateTime: setTo + ":00" }))}>Jump to this IST time</button>
          <button className="ghost" onClick={() => time.mutate(() => staff.post("/api/v1/dev/clock/reset"))}>Reset to real time</button>
        </div>
        <div className="muted small">
          Time moves event by event: the clock stops at every due reminder, message and daily-log check and the workers run there, so jumping a day behaves exactly like waiting a day.
          Quiet-hours demo: jump to 19:30 IST and enroll a student. Reminder 1 falls due at 23:30, so the student page shows it moved to 08:00–08:20. Advance 12 h to watch it go out.
        </div>
        <ErrorBox error={time.error} />
        {lastRun && (
          <div className="small">
            Stopped at {lastRun.steps.length} point(s):{" "}
            {lastRun.steps.map((s) => <span key={s.at} style={{ marginRight: 10 }}>{ist(s.at)} ({s.actions} actions)</span>)}
          </div>
        )}
      </div>

      <div className="card stack">
        <h2>Simulate a Razorpay payment</h2>
        <div className="form-grid">
          <label>Student<input value={payment.studentName} onChange={(e) => setPayment({ ...payment, studentName: e.target.value })} /></label>
          <label>Student phone<input value={payment.studentPhone} onChange={(e) => setPayment({ ...payment, studentPhone: e.target.value })} /></label>
          <label>Parent<input value={payment.parentName} onChange={(e) => setPayment({ ...payment, parentName: e.target.value })} /></label>
          <label>Parent phone<input value={payment.parentPhone} onChange={(e) => setPayment({ ...payment, parentPhone: e.target.value })} /></label>
          <label>Parent email<input value={payment.parentEmail} onChange={(e) => setPayment({ ...payment, parentEmail: e.target.value })} /></label>
          <label>Deliver the webhook N times at once<input type="number" min={1} max={10} value={payment.duplicateCount} onChange={(e) => setPayment({ ...payment, duplicateCount: Number(e.target.value) })} /></label>
        </div>
        <div className="row">
          <button disabled={pay.isPending} onClick={() => pay.mutate()}>Send signed webhook</button>
          <span className="muted small">Same payment id each time: only one onboarding starts.</span>
        </div>
        <ErrorBox error={pay.error} />
        {paymentResult != null && <pre className="mono small" style={{ whiteSpace: "pre-wrap", background: "#f3f2ed", padding: 10, borderRadius: 8 }}>{JSON.stringify(paymentResult, null, 2)}</pre>}
      </div>

      <div className="card stack">
        <h2>Provider failures</h2>
        <table>
          <tbody>
            {Object.entries(providers.data ?? {}).map(([channel, m]) => (
              <tr key={channel}>
                <td><strong>{channel}</strong></td>
                <td className="row">
                  {(["None", "Transient", "Permanent"] as Mode[]).map((x) => (
                    <button key={x} className={`small ${x === m ? "" : "secondary"}`} onClick={() => mode.mutate({ channel, m: x })}>{x === "None" ? "Working" : x}</button>
                  ))}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
        <div className="muted small">
          Transient: retried at +1, +5 and +15 min, then falls back to the next channel. Permanent: falls back immediately.
          Built-in bad contacts: phone numbers starting +91000 and emails containing "bounce".
        </div>
      </div>

      <div className="card stack">
        <h2>Walk the flow</h2>
        <ol className="small" style={{ margin: 0, paddingLeft: 18, lineHeight: 1.8 }}>
          <li>Send a payment above (or <Link to="/admin/trials/new">grant a trial</Link>).</li>
          <li>Open the <Link to="/admin/outbox">Outbox</Link> and click the parent's form link to fill the form as the parent.</li>
          <li>Click the app link in the next message, log in with the student or parent phone and code 123456.</li>
          <li>Answer the onboarding questions; the student becomes Active.</li>
          <li>Advance a day without logging study to see the Stage 6 nudges.</li>
        </ol>
      </div>
    </div>
  );
}
