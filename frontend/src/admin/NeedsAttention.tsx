import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "react-router-dom";
import { staff } from "../api/client";
import type { NeedsAttentionItem } from "../api/types";
import { humanize, ist } from "../lib/format";
import { Empty, ErrorBox, Loading, Pill, StagePill } from "../components/ui";

const TYPES: { key: string; label: string; tone: string }[] = [
  { key: "dead_letter", label: "Undeliverable", tone: "bad" },
  { key: "invalid_phone", label: "Invalid phone", tone: "bad" },
  { key: "bounced_email", label: "Bounced email", tone: "bad" },
  { key: "escalated", label: "Escalated", tone: "bad" },
  { key: "stuck", label: "Stuck", tone: "warn" },
  { key: "failed_send", label: "Failed, fell back", tone: "warn" },
  { key: "job_failed", label: "Job failed", tone: "warn" },
  { key: "paused", label: "Paused", tone: "" },
];

export default function NeedsAttention() {
  const qc = useQueryClient();
  const [type, setType] = useState("");
  const q = useQuery({
    queryKey: ["needs-attention", type],
    queryFn: () => staff.get<{ items: NeedsAttentionItem[] }>(`/api/v1/admin/needs-attention${type ? `?type=${type}` : ""}`),
    refetchInterval: 4000,
  });
  const retry = useMutation({
    mutationFn: (id: string) => staff.post(`/api/v1/admin/notifications/${id}/retry`),
    onSuccess: () => qc.invalidateQueries(),
  });

  const items = q.data?.items ?? [];
  const counts = Object.fromEntries(TYPES.map((t) => [t.key, items.filter((i) => i.type === t.key).length]));

  return (
    <div className="stack">
      <div className="page-head">
        <div>
          <h1>Needs attention</h1>
          <div className="muted">Everything automation couldn't finish on its own. Each row says what to do.</div>
        </div>
        <select value={type} onChange={(e) => setType(e.target.value)}>
          <option value="">All types</option>
          {TYPES.map((t) => <option key={t.key} value={t.key}>{t.label}</option>)}
        </select>
      </div>
      {!type && (
        <div className="row">
          {TYPES.filter((t) => counts[t.key] > 0).map((t) => (
            <Pill key={t.key} tone={t.tone}>{counts[t.key]} {t.label.toLowerCase()}</Pill>
          ))}
        </div>
      )}
      <ErrorBox error={q.error ?? retry.error} />
      <div className="card" style={{ padding: 0 }}>
        {q.isLoading ? (
          <Loading />
        ) : items.length === 0 ? (
          <Empty>Nothing needs attention. Automation is handling everyone.</Empty>
        ) : (
          <table>
            <thead>
              <tr><th>Issue</th><th>Student</th><th>What happened</th><th>What to do</th><th>When</th><th /></tr>
            </thead>
            <tbody>
              {items.map((i, idx) => {
                const t = TYPES.find((x) => x.key === i.type);
                return (
                  <tr key={idx}>
                    <td><Pill tone={t?.tone}>{t?.label ?? humanize(i.type)}</Pill></td>
                    <td><Link to={`/admin/students/${i.studentId}`}>{i.studentName}</Link><div><StagePill stage={i.stage} /></div></td>
                    <td className="small body-cell">{i.detail}</td>
                    <td className="small">{i.suggestedFix}</td>
                    <td className="small muted">{ist(i.at)}</td>
                    <td>
                      {i.notificationId && i.type === "dead_letter" && (
                        <button className="small secondary" onClick={() => retry.mutate(i.notificationId!)}>Retry</button>
                      )}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        )}
      </div>
    </div>
  );
}
