import { useQuery, useQueryClient } from "@tanstack/react-query";
import { NavLink, Navigate, Outlet, useNavigate } from "react-router-dom";
import { staff, tokens, api } from "../api/client";
import type { ClockInfo, NeedsAttentionItem } from "../api/types";

export default function AdminLayout() {
  const navigate = useNavigate();
  const qc = useQueryClient();
  const signedIn = !!tokens.get("staff");

  const me = useQuery({
    queryKey: ["me"],
    queryFn: () => staff.get<{ name: string; email: string; role: "Admin" | "Cro" }>("/api/v1/auth/me"),
    enabled: signedIn,
  });
  const attention = useQuery({
    queryKey: ["needs-attention-count"],
    queryFn: () => staff.get<{ items: NeedsAttentionItem[] }>("/api/v1/admin/needs-attention"),
    enabled: signedIn,
    refetchInterval: 5000,
  });

  if (!signedIn || me.isError) return <Navigate to="/login" replace />;

  const urgent = attention.data?.items.filter((i) => i.type !== "paused").length ?? 0;
  const isAdmin = me.data?.role === "Admin";

  return (
    <div className="shell">
      <nav className="sidebar">
        <div className="brand">
          Alcovia<span>Onboarding engine</span>
        </div>
        <NavLink to="/admin/pipeline">Pipeline</NavLink>
        <NavLink to="/admin/needs-attention">
          Needs attention {urgent > 0 && <span className="count-badge">{urgent}</span>}
        </NavLink>
        <NavLink to="/admin/outbox">Outbox</NavLink>
        <NavLink to="/admin/trials/new">Grant trial</NavLink>
        <NavLink to="/admin/settings">Settings</NavLink>
        <NavLink to="/admin/templates">Templates</NavLink>
        <NavLink to="/admin/onboarding-flow">Onboarding flow</NavLink>
        <NavLink to="/admin/dev">Demo tools</NavLink>
        <div className="spacer" />
        <div className="who">
          {me.data?.name}
          <br />
          {me.data?.role === "Cro" ? "CRO" : "Admin"}
          {!isAdmin && me.data && " · config is read-only"}
        </div>
        <a
          href="#"
          onClick={(e) => {
            e.preventDefault();
            tokens.clear("staff");
            qc.clear();
            navigate("/login");
          }}
        >
          Sign out
        </a>
      </nav>
      <main className="main">
        <ClockBar />
        <Outlet />
      </main>
    </div>
  );
}

/** Always shows the (possibly simulated) IST time, so demo time travel is never confusing. */
function ClockBar() {
  const clock = useQuery({
    queryKey: ["clock"],
    queryFn: () => api<ClockInfo>("/api/v1/dev/clock"),
    refetchInterval: 5000,
    retry: false,
  });
  if (!clock.data) return <div className="clockbar muted">Server time unavailable</div>;
  const c = clock.data;
  const [date, time] = c.simulatedIst.split("T");
  return (
    <div className="clockbar">
      <span className="muted">Now (IST)</span>
      <span className="time">
        {new Date(date + "T00:00:00").toLocaleDateString("en-IN", { day: "2-digit", month: "short", weekday: "short" })} · {time.slice(0, 5)}
      </span>
      <span className={`pill ${c.inSendWindow ? "good" : "warn"}`}>{c.inSendWindow ? "Sending window open" : "Quiet hours"}</span>
      {c.offsetHours > 0 && <span className="pill info">Simulated: +{c.offsetHours} h</span>}
      <span className="grow" />
      <span className="muted small">Window {c.window}</span>
    </div>
  );
}
