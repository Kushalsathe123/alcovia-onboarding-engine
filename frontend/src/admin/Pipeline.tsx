import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "react-router-dom";
import { staff } from "../api/client";
import type { Page, PipelineSummary, Stage, StudentRow } from "../api/types";
import { STAGES, STAGE_LABEL } from "../api/types";
import { duration, fromNow, ist } from "../lib/format";
import { ErrorBox, Loading, Pill, StagePill } from "../components/ui";

export default function Pipeline() {
  const navigate = useNavigate();
  const [view, setView] = useState<"board" | "table">("board");
  const [q, setQ] = useState("");
  const [status, setStatus] = useState("");

  const summary = useQuery({
    queryKey: ["pipeline-summary"],
    queryFn: () => staff.get<PipelineSummary>("/api/v1/admin/pipeline/summary"),
    refetchInterval: 4000,
  });
  const params = new URLSearchParams({ pageSize: "200" });
  if (q) params.set("q", q);
  if (status) params.set("status", status);
  const students = useQuery({
    queryKey: ["students", q, status],
    queryFn: () => staff.get<{ serverNow: string; result: Page<StudentRow> }>(`/api/v1/admin/students?${params}`),
    refetchInterval: 4000,
  });

  const s = summary.data;
  const rows = students.data?.result.items ?? [];
  const now = students.data?.serverNow ?? new Date().toISOString();

  return (
    <div className="stack">
      <div className="page-head">
        <div>
          <h1>Pipeline</h1>
          <div className="muted">Every student's real stage, and how long they've been there.</div>
        </div>
        <div className="row">
          <input placeholder="Search name, parent, phone" value={q} onChange={(e) => setQ(e.target.value)} style={{ width: 240 }} />
          <select value={status} onChange={(e) => setStatus(e.target.value)}>
            <option value="">All</option>
            <option value="active">Running normally</option>
            <option value="paused">Paused</option>
            <option value="escalated">Escalated</option>
          </select>
          <button className="secondary" onClick={() => setView(view === "board" ? "table" : "board")}>
            {view === "board" ? "Table view" : "Board view"}
          </button>
          <button onClick={() => navigate("/admin/trials/new")}>Grant trial</button>
        </div>
      </div>

      <ErrorBox error={summary.error ?? students.error} />

      {s && (
        <div className="grid four">
          {s.stages.map((st) => (
            <div key={st.stage} className="card stat">
              <div className="label">{STAGE_LABEL[st.stage]}</div>
              <div className="value">{st.count}</div>
              <div className="sub row">
                {st.stuck > 0 && <Pill tone="warn">{st.stuck} stuck &gt; {s.stuckAfterHours} h</Pill>}
                {st.escalated > 0 && <Pill tone="bad">{st.escalated} escalated</Pill>}
                {st.paused > 0 && <Pill>{st.paused} paused</Pill>}
                {st.stuck + st.escalated + st.paused === 0 && <span className="muted">All moving</span>}
              </div>
            </div>
          ))}
        </div>
      )}

      {students.isLoading ? (
        <Loading />
      ) : view === "board" ? (
        <div className="board">
          {STAGES.map((stage) => (
            <Column key={stage} stage={stage} rows={rows.filter((r) => r.stage === stage)} now={now} stuckAfter={s?.stuckAfterHours ?? 24} />
          ))}
        </div>
      ) : (
        <div className="card" style={{ padding: 0 }}>
          <table>
            <thead>
              <tr>
                <th>Student</th>
                <th>Stage</th>
                <th>In stage</th>
                <th>Flags</th>
                <th>Next automatic action</th>
                <th>CRO</th>
                <th>Parent</th>
              </tr>
            </thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.id} className="clickable" onClick={() => navigate(`/admin/students/${r.id}`)}>
                  <td>
                    <strong>{r.name}</strong>
                    <div className="muted small">{r.source === "Trial" ? "Trial" : "Paid"} · {ist(r.createdAt)}</div>
                  </td>
                  <td><StagePill stage={r.stage} /></td>
                  <td>{duration(r.hoursInStage)}</td>
                  <td><Flags r={r} /></td>
                  <td>{r.nextAction ? `${r.nextAction} ${fromNow(r.nextActionAt, now)}` : <span className="muted">—</span>}</td>
                  <td>{r.croName ?? "—"}</td>
                  <td>{r.parentName}<div className="muted small">{r.parentPhone}</div></td>
                </tr>
              ))}
            </tbody>
          </table>
          {rows.length === 0 && <div className="empty">No students yet. Simulate a payment or grant a trial.</div>}
        </div>
      )}
    </div>
  );
}

function Column({ stage, rows, now, stuckAfter }: { stage: Stage; rows: StudentRow[]; now: string; stuckAfter: number }) {
  return (
    <div className="column">
      <div className="column-head">
        <span>{STAGE_LABEL[stage]}</span>
        <span className="muted">{rows.length}</span>
      </div>
      {rows.map((r) => {
        const cls = r.stage === "Active" ? "" : r.hoursInStage > stuckAfter * 2 ? "very-stuck" : r.hoursInStage > stuckAfter ? "stuck" : "";
        return (
          <Link key={r.id} to={`/admin/students/${r.id}`} className={`scard ${cls}`}>
            <div className="row between">
              <span className="name">{r.name}</span>
              <span className="muted small">{duration(r.hoursInStage)}</span>
            </div>
            <div className="muted small">{r.parentName} · {r.croName ?? "no CRO"}</div>
            <div className="row" style={{ marginTop: 6 }}>
              <Flags r={r} />
              {r.nextAction && <span className="muted small">{r.nextAction} {fromNow(r.nextActionAt, now)}</span>}
            </div>
          </Link>
        );
      })}
      {rows.length === 0 && <div className="muted small" style={{ padding: 6 }}>Nobody here</div>}
    </div>
  );
}

function Flags({ r }: { r: StudentRow }) {
  return (
    <>
      {r.paused && <Pill>Paused</Pill>}
      {r.escalated && <Pill tone="bad">Escalated</Pill>}
      {r.stuck && !r.escalated && <Pill tone="warn">Stuck</Pill>}
      {r.phoneStatus && r.phoneStatus !== "Ok" && <Pill tone="bad">Bad phone</Pill>}
      {r.emailStatus && r.emailStatus !== "Ok" && <Pill tone="bad">Bounced email</Pill>}
    </>
  );
}
