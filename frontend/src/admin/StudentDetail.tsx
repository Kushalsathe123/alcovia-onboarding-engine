import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useParams } from "react-router-dom";
import { newIdempotencyKey, staff } from "../api/client";
import type { Cro, NotificationDto, SessionDto, StudentDetail, TimelineItem } from "../api/types";
import { Linkify } from "../components/Linkify";
import { duration, fromNow, humanize, ist } from "../lib/format";
import { ErrorBox, Loading, Pill, StagePill, StatusPill } from "../components/ui";

export default function StudentDetailPage() {
  const { id } = useParams();
  const [tab, setTab] = useState<"timeline" | "messages" | "answers" | "sessions">("timeline");
  const detail = useQuery({
    queryKey: ["student", id],
    queryFn: () => staff.get<{ serverNow: string; student: StudentDetail }>(`/api/v1/admin/students/${id}`),
    refetchInterval: 4000,
  });

  if (detail.isLoading) return <Loading />;
  if (detail.error) return <ErrorBox error={detail.error} />;
  const { student: s, serverNow } = detail.data!;

  return (
    <div className="stack">
      <div className="page-head">
        <div>
          <div className="small"><Link to="/admin/pipeline">← Pipeline</Link></div>
          <h1>{s.name}</h1>
          <div className="row">
            <StagePill stage={s.stage} />
            <span className="muted">for {duration(s.hoursInStage)}</span>
            {s.paused && <Pill>Paused: {s.pauseReason}</Pill>}
            {s.escalatedAt && <Pill tone="bad">Escalated</Pill>}
            <Pill>{s.source === "Trial" ? "Trial" : "Paid"}</Pill>
          </div>
        </div>
      </div>

      {s.escalatedAt && (
        <div className="alert bad">
          <strong>Escalated {ist(s.escalatedAt)}.</strong> {s.escalationReason}
        </div>
      )}

      <div className="grid two">
        <div className="card">
          <h2>Details</h2>
          <dl className="kv">
            <dt>Parent</dt>
            <dd>
              {s.parent?.name}
              <br />
              {s.parent?.phone} {s.parent?.phoneStatus !== "Ok" && <Pill tone="bad">{s.parent?.phoneStatus}</Pill>}
              <br />
              {s.parent?.email} {s.parent?.emailStatus !== "Ok" && <Pill tone="bad">{s.parent?.emailStatus}</Pill>}
            </dd>
            <dt>Student phone</dt>
            <dd>{s.phone ?? "—"}</dd>
            <dt>School / grade</dt>
            <dd>{s.school ? `${s.school}, grade ${s.grade}` : "—"}{s.city ? ` · ${s.city}` : ""}</dd>
            <dt>CRO</dt>
            <dd>{s.croName ?? "—"}</dd>
            <dt>Entered pipeline</dt>
            <dd>{ist(s.createdAt)}</dd>
            <dt>Form completed</dt>
            <dd>{ist(s.formCompletedAt)}</dd>
            <dt>App link</dt>
            <dd>{s.appLink ? (s.appLink.clickCount > 0 ? `Clicked ${s.appLink.clickCount}× (first ${ist(s.appLink.firstClickedAt)})` : "Sent, not clicked yet") : "—"}</dd>
            <dt>First app login</dt>
            <dd>{ist(s.firstLoginAt)}</dd>
            <dt>Activated</dt>
            <dd>{ist(s.activatedAt)}</dd>
          </dl>
        </div>

        <div className="card stack">
          <h2>Automation</h2>
          <div className="small">
            Reminders sent in this stage: <strong>{s.remindersSentThisStage}</strong> · cycle {s.reminderCycle}
          </div>
          {s.upcomingJobs.length === 0 ? (
            <div className="muted">Nothing scheduled.</div>
          ) : (
            <table>
              <tbody>
                {s.upcomingJobs.map((j) => (
                  <tr key={j.id}>
                    <td>{j.type === "Escalate" ? "Escalate to CRO" : `Reminder #${j.reminderNumber}`}</td>
                    <td>{ist(j.runAt)}</td>
                    <td className="muted">{fromNow(j.runAt, serverNow)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          <Actions s={s} />
        </div>
      </div>

      <div className="card">
        <div className="tabs">
          {(["timeline", "messages", "answers", "sessions"] as const).map((t) => (
            <button key={t} className={tab === t ? "on" : ""} onClick={() => setTab(t)}>
              {t === "timeline" ? "Timeline" : t === "messages" ? "Notification history" : t === "answers" ? "Onboarding answers" : "Classes & sessions"}
            </button>
          ))}
        </div>
        {tab === "timeline" && <Timeline id={s.id} />}
        {tab === "messages" && <Messages id={s.id} />}
        {tab === "answers" && <Answers id={s.id} />}
        {tab === "sessions" && <Sessions id={s.id} serverNow={serverNow} active={s.stage === "Active"} />}
      </div>
    </div>
  );
}

function Actions({ s }: { s: StudentDetail }) {
  const qc = useQueryClient();
  const [msg, setMsg] = useState<string | null>(null);
  const [contact, setContact] = useState({ parentPhone: "", parentEmail: "", studentPhone: "" });
  const cros = useQuery({ queryKey: ["cros"], queryFn: () => staff.get<Cro[]>("/api/v1/admin/cros") });

  const act = useMutation({
    mutationFn: async (fn: () => Promise<unknown>) => fn(),
    onSuccess: (r) => {
      const m = (r as { message?: string } | null)?.message;
      setMsg(m ?? "Done.");
      qc.invalidateQueries();
    },
    onError: () => setMsg(null),
  });

  const resend = (step: string) => act.mutate(() => staff.post(`/api/v1/admin/students/${s.id}/resend`, { step }, { "Idempotency-Key": newIdempotencyKey() }));

  return (
    <div className="stack" style={{ borderTop: "1px solid var(--line)", paddingTop: 12 }}>
      <h3>Step in</h3>
      <ErrorBox error={act.error} />
      {msg && <div className="alert good">{msg}</div>}
      <div className="row">
        {s.paused ? (
          <button onClick={() => act.mutate(() => staff.post(`/api/v1/admin/students/${s.id}/resume`))}>Resume automation</button>
        ) : (
          <button className="secondary" onClick={() => {
            const reason = prompt("Why pause? (shown to the team)") ?? "";
            act.mutate(() => staff.post(`/api/v1/admin/students/${s.id}/pause`, { reason }));
          }}>Pause automation</button>
        )}
        {s.stage === "AwaitingParentForm" && <button className="secondary" onClick={() => resend("parent_form_link")}>Resend form link</button>}
        {s.stage === "AwaitingAppLogin" && <button className="secondary" onClick={() => resend("app_link")}>Resend app link</button>}
        <button className="secondary" onClick={() => resend("cro_alert")}>Alert CRO</button>
        {s.escalatedAt && (
          <button className="danger" onClick={() => {
            const note = prompt("Resolution note (e.g. 'Called parent, will fill tonight')") ?? "";
            act.mutate(() => staff.post(`/api/v1/admin/students/${s.id}/escalation/resolve`, { note, restartReminders: true }));
          }}>Resolve escalation</button>
        )}
      </div>
      <details>
        <summary className="small">Fix contact details or reassign CRO</summary>
        <div className="stack" style={{ marginTop: 10 }}>
          <div className="form-grid">
            <label>Parent phone<input placeholder={s.parent?.phone} value={contact.parentPhone} onChange={(e) => setContact({ ...contact, parentPhone: e.target.value })} /></label>
            <label>Parent email<input placeholder={s.parent?.email} value={contact.parentEmail} onChange={(e) => setContact({ ...contact, parentEmail: e.target.value })} /></label>
            <label>Student phone<input placeholder={s.phone ?? ""} value={contact.studentPhone} onChange={(e) => setContact({ ...contact, studentPhone: e.target.value })} /></label>
          </div>
          <div className="row">
            <button className="secondary" onClick={() => act.mutate(async () => {
              await staff.patch(`/api/v1/admin/students/${s.id}/contact`, contact);
              setContact({ parentPhone: "", parentEmail: "", studentPhone: "" });
            })}>Save contact</button>
            <select defaultValue="" onChange={(e) => e.target.value && act.mutate(() => staff.patch(`/api/v1/admin/students/${s.id}/cro`, { croId: e.target.value }))}>
              <option value="">Reassign CRO…</option>
              {cros.data?.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
            </select>
          </div>
        </div>
      </details>
    </div>
  );
}

function Timeline({ id }: { id: string }) {
  const q = useQuery({ queryKey: ["timeline", id], queryFn: () => staff.get<TimelineItem[]>(`/api/v1/admin/students/${id}/timeline`), refetchInterval: 4000 });
  if (!q.data) return <Loading />;
  return (
    <ul className="timeline">
      {q.data.map((t, i) => (
        <li key={i}>
          <span className="muted small">{ist(t.at)}</span>
          <div>
            <div className="row">
              <Pill tone={t.kind === "stage" ? "accent" : t.kind === "action" ? "info" : ""}>{t.kind}</Pill>
              <strong>{humanize(t.title)}</strong>
              {t.status && <StatusPill status={t.status} />}
            </div>
            {t.detail && <div className="muted small" style={{ marginTop: 3 }}>{t.detail}</div>}
          </div>
        </li>
      ))}
    </ul>
  );
}

function Messages({ id }: { id: string }) {
  const qc = useQueryClient();
  const q = useQuery({ queryKey: ["student-messages", id], queryFn: () => staff.get<NotificationDto[]>(`/api/v1/admin/students/${id}/notifications`), refetchInterval: 4000 });
  const retry = useMutation({
    mutationFn: (nid: string) => staff.post(`/api/v1/admin/notifications/${nid}/retry`),
    onSuccess: () => qc.invalidateQueries(),
  });
  if (!q.data) return <Loading />;
  return (
    <>
      <ErrorBox error={retry.error} />
      <table>
        <thead>
          <tr><th>Created</th><th>To</th><th>Message</th><th>Status</th><th>Attempts</th><th /></tr>
        </thead>
        <tbody>
          {q.data.map((n) => (
            <tr key={n.id}>
              <td className="small">{ist(n.createdAt)}{n.isOverride && <div><Pill tone="info">manual</Pill></div>}</td>
              <td className="small">{n.recipient} · {n.channel}<div className="muted">{n.toAddress || "no address"}</div></td>
              <td className="body-cell small">
                <strong>{n.templateKey}</strong>{n.fallbackOfId && <> <Pill tone="warn">fallback</Pill></>}
                <div className="muted"><Linkify text={n.body} /></div>
              </td>
              <td>
                <StatusPill status={n.status} />
                {n.status === "Queued" && <div className="muted small">at {ist(n.nextAttemptAt)}</div>}
                {n.lastError && <div className="small" style={{ color: "var(--bad)" }}>{n.lastError}</div>}
              </td>
              <td className="small">
                {n.attemptLog?.map((a) => (
                  <div key={a.attemptNo + a.at}>#{a.attemptNo} {humanize(a.outcome)} <span className="muted">{ist(a.at)}</span></div>
                ))}
              </td>
              <td>{(n.status === "Dead" || n.status === "Failed") && <button className="small secondary" onClick={() => retry.mutate(n.id)}>Retry</button>}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </>
  );
}

function Answers({ id }: { id: string }) {
  const q = useQuery({ queryKey: ["answers", id], queryFn: () => staff.get<{ questionKey: string; value: unknown; answeredAt: string }[]>(`/api/v1/admin/students/${id}/answers`) });
  if (!q.data) return <Loading />;
  if (q.data.length === 0) return <div className="muted">No answers yet.</div>;
  return (
    <table>
      <tbody>
        {q.data.map((a) => (
          <tr key={a.questionKey}>
            <td><code>{a.questionKey}</code></td>
            <td>{Array.isArray(a.value) ? a.value.join(", ") : String(a.value)}</td>
            <td className="muted small">{ist(a.answeredAt)}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

/** "2026-12-13T19:30" typed as IST wall-clock time -> UTC ISO string. */
function istInputToUtc(v: string) {
  return new Date(`${v}:00+05:30`).toISOString();
}

function utcToIstInput(utc: string) {
  const d = new Date(new Date(utc).getTime() + 330 * 60_000);
  return d.toISOString().slice(0, 16);
}

function Sessions({ id, serverNow, active }: { id: string; serverNow: string; active: boolean }) {
  const qc = useQueryClient();
  const q = useQuery({ queryKey: ["sessions", id], queryFn: () => staff.get<SessionDto[]>(`/api/v1/admin/students/${id}/sessions`), refetchInterval: 4000 });
  const [form, setForm] = useState({ kind: "Mentor", title: "", at: utcToIstInput(new Date(new Date(serverNow).getTime() + 3 * 3600_000).toISOString()) });
  const act = useMutation({
    mutationFn: async (fn: () => Promise<unknown>) => fn(),
    onSuccess: () => qc.invalidateQueries(),
  });

  return (
    <div className="stack">
      <ErrorBox error={act.error} />
      {!active && <div className="muted small">Session nudges run once the student is Active.</div>}
      <div className="row">
        <select value={form.kind} onChange={(e) => setForm({ ...form, kind: e.target.value })}>
          <option value="Mentor">Mentor session</option>
          <option value="Class">Class</option>
        </select>
        <input placeholder="Title, e.g. Weekly mentor check-in" value={form.title} onChange={(e) => setForm({ ...form, title: e.target.value })} />
        <input type="datetime-local" value={form.at} onChange={(e) => setForm({ ...form, at: e.target.value })} />
        <span className="muted small">IST</span>
        <button className="secondary" disabled={!form.title.trim() || !form.at} onClick={() => act.mutate(async () => {
          await staff.post(`/api/v1/admin/students/${id}/sessions`, { kind: form.kind, title: form.title, scheduledAtUtc: istInputToUtc(form.at) });
          setForm({ ...form, title: "" });
        })}>Schedule</button>
      </div>
      {!q.data ? <Loading /> : q.data.length === 0 ? <div className="muted">No sessions yet.</div> : (
        <table>
          <thead><tr><th>When</th><th>Session</th><th>Status</th><th /></tr></thead>
          <tbody>
            {q.data.map((x) => (
              <tr key={x.id}>
                <td className="small">{ist(x.scheduledAt)}<div className="muted">{fromNow(x.scheduledAt, serverNow)}</div></td>
                <td>{x.kind === "Mentor" ? "Mentor session" : "Class"}: <strong>{x.title}</strong></td>
                <td><Pill tone={x.status === "Missed" ? "bad" : x.status === "Attended" ? "good" : ""}>{x.status}</Pill></td>
                <td className="row">
                  {x.status !== "Attended" && <button className="small secondary" onClick={() => act.mutate(() => staff.post(`/api/v1/admin/sessions/${x.id}/status`, { status: "Attended" }))}>Mark attended</button>}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </div>
  );
}
