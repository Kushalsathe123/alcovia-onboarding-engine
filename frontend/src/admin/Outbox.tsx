import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router-dom";
import { staff } from "../api/client";
import type { NotificationDto, Page } from "../api/types";
import { Linkify } from "../components/Linkify";
import { ist } from "../lib/format";
import { Empty, ErrorBox, Loading, Pill, StatusPill } from "../components/ui";

/** Every message the system has queued or "sent" (providers are mocked), with its rendered text. */
export default function Outbox() {
  const [status, setStatus] = useState("");
  const [channel, setChannel] = useState("");
  const [recipient, setRecipient] = useState("");
  const params = new URLSearchParams({ pageSize: "100" });
  if (status) params.set("status", status);
  if (channel) params.set("channel", channel);
  if (recipient) params.set("recipient", recipient);

  const q = useQuery({
    queryKey: ["outbox", status, channel, recipient],
    queryFn: () => staff.get<Page<NotificationDto>>(`/api/v1/admin/notifications?${params}`),
    refetchInterval: 3000,
  });

  return (
    <div className="stack">
      <div className="page-head">
        <div>
          <h1>Outbox</h1>
          <div className="muted">What was sent, on which channel, and whether it arrived. Providers are mocked, so this is what would have gone out.</div>
        </div>
        <div className="row">
          <select value={status} onChange={(e) => setStatus(e.target.value)}>
            <option value="">Any status</option>
            {["Queued", "Sending", "Sent", "Delivered", "Failed", "Dead"].map((s) => <option key={s}>{s}</option>)}
          </select>
          <select value={channel} onChange={(e) => setChannel(e.target.value)}>
            <option value="">Any channel</option>
            {["WhatsApp", "Sms", "Email"].map((s) => <option key={s}>{s}</option>)}
          </select>
          <select value={recipient} onChange={(e) => setRecipient(e.target.value)}>
            <option value="">Anyone</option>
            {["Parent", "Student", "Cro"].map((s) => <option key={s}>{s}</option>)}
          </select>
        </div>
      </div>
      <ErrorBox error={q.error} />
      <div className="card" style={{ padding: 0 }}>
        {q.isLoading ? (
          <Loading />
        ) : !q.data || q.data.items.length === 0 ? (
          <Empty>No messages yet.</Empty>
        ) : (
          <table>
            <thead>
              <tr><th>Created</th><th>Student</th><th>To</th><th>Message</th><th>Status</th></tr>
            </thead>
            <tbody>
              {q.data.items.map((n) => (
                <tr key={n.id}>
                  <td className="small">{ist(n.createdAt)}</td>
                  <td><Link to={`/admin/students/${n.studentId}`}>{n.studentName}</Link></td>
                  <td className="small">
                    <strong>{n.recipient}</strong> · {n.channel}
                    <div className="muted">{n.toAddress || "—"}</div>
                  </td>
                  <td className="body-cell small">
                    <div className="row">
                      <code>{n.templateKey}</code>
                      {n.fallbackOfId && <Pill tone="warn">fallback</Pill>}
                      {n.isOverride && <Pill tone="info">manual</Pill>}
                    </div>
                    {n.subject && <div><strong>{n.subject}</strong></div>}
                    <div className="muted"><Linkify text={n.body} /></div>
                  </td>
                  <td>
                    <StatusPill status={n.status} />
                    <div className="muted small">
                      {n.status === "Queued" ? `due ${ist(n.nextAttemptAt)}` : n.sentAt ? `sent ${ist(n.sentAt)}` : ""}
                    </div>
                    {n.attempts > 1 && <div className="muted small">{n.attempts} attempts</div>}
                    {n.lastError && <div className="small" style={{ color: "var(--bad)" }}>{n.lastError}</div>}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
      {q.data && q.data.total > q.data.items.length && <div className="muted small">Showing the latest {q.data.items.length} of {q.data.total}.</div>}
    </div>
  );
}
