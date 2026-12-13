import { useEffect, useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { staff } from "../api/client";
import type { Channel, EngineSettings } from "../api/types";
import { ErrorBox, Loading } from "../components/ui";

export default function SettingsPage() {
  const qc = useQueryClient();
  const q = useQuery({ queryKey: ["settings"], queryFn: () => staff.get<{ version: number; settings: EngineSettings }>("/api/v1/admin/settings") });
  const [s, setS] = useState<EngineSettings | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [saved, setSaved] = useState(false);

  useEffect(() => { if (q.data) setS(q.data.settings); }, [q.data]);
  if (!s || !q.data) return <Loading />;

  const num = (k: keyof EngineSettings) => (e: React.ChangeEvent<HTMLInputElement>) => { setSaved(false); setS({ ...s, [k]: Number(e.target.value) }); };
  const str = (k: keyof EngineSettings) => (e: React.ChangeEvent<HTMLInputElement>) => { setSaved(false); setS({ ...s, [k]: e.target.value }); };

  async function save() {
    setError(null);
    try {
      await staff.put("/api/v1/admin/settings", { version: q.data!.version, settings: s });
      setSaved(true);
      qc.invalidateQueries({ queryKey: ["settings"] });
      qc.invalidateQueries({ queryKey: ["clock"] });
    } catch (e) {
      setError(e);
    }
  }

  const perDay = Math.floor(((toMin(s.sendWindowEnd) - toMin(s.sendWindowStart)) / 60) / s.parentFormReminderIntervalHours);

  return (
    <div className="stack" style={{ maxWidth: 900 }}>
      <div className="page-head">
        <div>
          <h1>Settings</h1>
          <div className="muted">Changes apply to the next scheduled action. Already-scheduled reminders keep their time.</div>
        </div>
        <button onClick={save}>Save settings</button>
      </div>
      <ErrorBox error={error} />
      {saved && <div className="alert good">Saved.</div>}

      <div className="card stack">
        <h2>Reminders (parent form and app install)</h2>
        <div className="form-grid">
          <label>Parent form interval (hours)<input type="number" step="0.25" value={s.parentFormReminderIntervalHours} onChange={num("parentFormReminderIntervalHours")} /></label>
          <label>App login interval (hours)<input type="number" step="0.25" value={s.appLoginReminderIntervalHours} onChange={num("appLoginReminderIntervalHours")} /></label>
          <label>Max reminders per stage<input type="number" value={s.maxReminders} onChange={num("maxReminders")} /></label>
          <label>Ask CRO to call at reminder #<input type="number" value={s.croCallAtReminder} onChange={num("croCallAtReminder")} /></label>
        </div>
        <div className="muted small">
          About {perDay} reminders a day inside the window, so {s.maxReminders} reminders cover roughly {Math.ceil(s.maxReminders / Math.max(perDay, 1))} day(s) before escalation.
        </div>
      </div>

      <div className="card stack">
        <h2>Quiet hours</h2>
        <div className="form-grid">
          <label>Send from<input type="time" value={s.sendWindowStart} onChange={str("sendWindowStart")} /></label>
          <label>Send until (exclusive)<input type="time" value={s.sendWindowEnd} onChange={str("sendWindowEnd")} /></label>
          <label>Time zone<input value={s.timeZone} onChange={str("timeZone")} /></label>
          <label>Spread deferred sends over (min)<input type="number" value={s.deferredJitterMinutes} onChange={num("deferredJitterMinutes")} /></label>
        </div>
        <div className="muted small">A message due outside the window is never skipped: it goes out at the next opening, spread over the jitter minutes.</div>
      </div>

      <div className="card stack">
        <h2>Delivery and links</h2>
        <div className="form-grid">
          <label>Retry delays (minutes, comma-separated)
            <input value={s.retryDelaysMinutes.join(", ")} onChange={(e) => setS({ ...s, retryDelaysMinutes: e.target.value.split(",").map((x) => Number(x.trim())).filter((x) => !Number.isNaN(x)) })} />
          </label>
          <label>Parent channel order
            <input value={s.parentChannelOrder.join(", ")} onChange={(e) => setS({ ...s, parentChannelOrder: e.target.value.split(",").map((x) => x.trim()).filter(Boolean) as Channel[] })} />
          </label>
          <label>Form link valid (days)<input type="number" value={s.parentFormLinkDays} onChange={num("parentFormLinkDays")} /></label>
          <label>App link valid (days)<input type="number" value={s.appLinkDays} onChange={num("appLinkDays")} /></label>
          <label>"Stuck" after (hours)<input type="number" value={s.stuckAfterHours} onChange={num("stuckAfterHours")} /></label>
        </div>
        <div className="muted small">Channels: WhatsApp, Sms, Email. A failed channel falls back to the next one in this order.</div>
      </div>

      <div className="card stack">
        <h2>Engagement (Stage 6): daily log</h2>
        <label className="inline">
          <input type="checkbox" checked={s.dailyLogRulesEnabled} onChange={(e) => setS({ ...s, dailyLogRulesEnabled: e.target.checked })} />
          Daily log rules enabled
        </label>
        <div className="form-grid">
          <label>Nudge student at<input type="time" value={s.dailyLogStudentNudgeAt} onChange={str("dailyLogStudentNudgeAt")} /></label>
          <label>Nudge parent next day at<input type="time" value={s.dailyLogParentNudgeAt} onChange={str("dailyLogParentNudgeAt")} /></label>
          <label>Escalate to CRO after missed days<input type="number" value={s.dailyLogEscalateAfterMissedDays} onChange={num("dailyLogEscalateAfterMissedDays")} /></label>
        </div>
      </div>

      <div className="card stack">
        <h2>Engagement (Stage 6): classes and mentor sessions</h2>
        <label className="inline">
          <input type="checkbox" checked={s.sessionRulesEnabled} onChange={(e) => setS({ ...s, sessionRulesEnabled: e.target.checked })} />
          Session rules enabled
        </label>
        <div className="form-grid">
          <label>Remind student and parent (hours before)<input type="number" step="0.25" value={s.sessionReminderHoursBefore} onChange={num("sessionReminderHoursBefore")} /></label>
          <label>Mark missed after (minutes past start)<input type="number" value={s.sessionMissedGraceMinutes} onChange={num("sessionMissedGraceMinutes")} /></label>
        </div>
        <div className="muted small">A session not marked attended by then is marked missed, and the student, parent and CRO are told.</div>
      </div>
    </div>
  );
}

function toMin(t: string) {
  const [h, m] = t.split(":").map(Number);
  return h * 60 + (m || 0);
}
