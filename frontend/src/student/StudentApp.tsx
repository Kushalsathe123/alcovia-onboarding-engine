import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, Navigate, useNavigate, useParams, useSearchParams } from "react-router-dom";
import { api, student, tokens } from "../api/client";
import { ErrorBox, Loading } from "../components/ui";

// A web stand-in for the Android app: download page, OTP login, adaptive onboarding, daily log.

function Phone({ children }: { children: React.ReactNode }) {
  return (
    <div className="public">
      <div className="phone">
        <div className="appbar">
          <span>Alcovia</span>
          {tokens.get("student") && (
            <button className="ghost small" onClick={() => { tokens.clear("student"); window.location.href = "/app/login"; }}>Log out</button>
          )}
        </div>
        {children}
      </div>
    </div>
  );
}

export function AppDownload() {
  const { token } = useParams();
  const [params] = useSearchParams();
  const expired = params.get("expired") === "1";
  return (
    <Phone>
      <h2>Get the Alcovia app</h2>
      {expired ? (
        <div className="alert warn">This download link has expired or was replaced. Use the latest message, or log in below if the app is already installed.</div>
      ) : (
        <p className="muted">This page stands in for the APK download. In production the tracked link {token ? <code>…{token.slice(-6)}</code> : null} serves the APK file.</p>
      )}
      <Link to="/app/login"><button style={{ width: "100%" }}>Install and open the app</button></Link>
      <p className="muted small">Installing alone isn't counted. Onboarding moves on at the first login, which is the reliable signal that the app works on this phone.</p>
    </Phone>
  );
}

export function AppLogin() {
  const navigate = useNavigate();
  const [phone, setPhone] = useState("");
  const [otp, setOtp] = useState("");
  const [sent, setSent] = useState(false);
  const [error, setError] = useState<unknown>(null);

  async function requestOtp(e: React.FormEvent) {
    e.preventDefault();
    setError(null);
    try {
      await api("/api/v1/app/auth/request-otp", { body: { phone } });
      setSent(true);
    } catch (err) { setError(err); }
  }

  async function verify(e: React.FormEvent) {
    e.preventDefault();
    setError(null);
    try {
      const r = await api<{ token: string; student: { stage: string } }>("/api/v1/app/auth/verify-otp", {
        body: { phone, otp, deviceId: deviceId(), appVersion: "web-sim-1.0" },
      });
      tokens.set("student", r.token);
      navigate(r.student.stage === "Active" ? "/app/home" : "/app/onboarding");
    } catch (err) { setError(err); }
  }

  return (
    <Phone>
      <h2>Log in</h2>
      <p className="muted small">Use your mobile number, or your parent's if you don't have one.</p>
      <ErrorBox error={error} />
      {!sent ? (
        <form className="stack" onSubmit={requestOtp}>
          <label>Mobile number<input value={phone} onChange={(e) => setPhone(e.target.value)} placeholder="98xxxxxxxx" inputMode="tel" /></label>
          <button disabled={!phone}>Send code</button>
        </form>
      ) : (
        <form className="stack" onSubmit={verify}>
          <label>Code sent to {phone}<input value={otp} onChange={(e) => setOtp(e.target.value)} placeholder="123456" inputMode="numeric" autoFocus /></label>
          <button disabled={otp.length < 6}>Verify</button>
          <p className="muted small">Demo code: 123456</p>
        </form>
      )}
    </Phone>
  );
}

interface Question { key: string; text: string; type: "single" | "multi" | "text" | "number"; options: string[] | null; helpText: string | null }
interface OnboardingDto { next: Question | null; content: { key: string; title: string; body: string }[]; complete: boolean; answered: number }

export function AppOnboarding() {
  const navigate = useNavigate();
  const qc = useQueryClient();
  const signedIn = !!tokens.get("student");
  const state = useQuery({ queryKey: ["onboarding"], queryFn: () => student.get<OnboardingDto>("/api/v1/app/onboarding/next"), enabled: signedIn });
  const [multi, setMulti] = useState<string[]>([]);
  const [text, setText] = useState("");

  const answer = useMutation({
    mutationFn: (body: { questionKey: string; value: unknown }) => student.post<OnboardingDto>("/api/v1/app/onboarding/answers", body),
    onSuccess: (r) => {
      setMulti([]);
      setText("");
      qc.setQueryData(["onboarding"], r);
      if (r.complete) setTimeout(() => navigate("/app/home"), 1200);
    },
  });

  if (!signedIn) return <Navigate to="/app/login" replace />;
  if (state.isLoading) return <Phone><Loading /></Phone>;
  if (state.error) return <Phone><ErrorBox error={state.error} /></Phone>;
  const s = state.data!;
  const q = s.next;

  return (
    <Phone>
      <div className="progress"><div style={{ width: `${Math.min(100, (s.answered / (s.answered + (q ? 3 : 0))) * 100)}%` }} /></div>
      {s.content.map((c) => (
        <div key={c.key} className="content-card"><strong>{c.title}</strong><div>{c.body}</div></div>
      ))}
      <ErrorBox error={answer.error} />
      {!q ? (
        <div className="stack">
          <h2>You're all set!</h2>
          <p className="muted">Taking you to your home screen…</p>
        </div>
      ) : (
        <div className="stack">
          <h2>{q.text}</h2>
          {q.helpText && <p className="muted small">{q.helpText}</p>}
          {q.type === "single" && q.options?.map((o) => (
            <button key={o} className="option" disabled={answer.isPending} onClick={() => answer.mutate({ questionKey: q.key, value: o })}>{o}</button>
          ))}
          {q.type === "multi" && (
            <>
              {q.options?.map((o) => (
                <button key={o} className={`option ${multi.includes(o) ? "on" : ""}`} onClick={() => setMulti(multi.includes(o) ? multi.filter((x) => x !== o) : [...multi, o])}>{o}</button>
              ))}
              <button disabled={!multi.length || answer.isPending} onClick={() => answer.mutate({ questionKey: q.key, value: multi })}>Next</button>
            </>
          )}
          {(q.type === "text" || q.type === "number") && (
            <form className="stack" onSubmit={(e) => { e.preventDefault(); answer.mutate({ questionKey: q.key, value: q.type === "number" ? Number(text) : text }); }}>
              <input value={text} onChange={(e) => setText(e.target.value)} type={q.type === "number" ? "number" : "text"} autoFocus />
              <button disabled={!text || answer.isPending}>Next</button>
            </form>
          )}
        </div>
      )}
    </Phone>
  );
}

interface LogsDto { today: string; items: { id: string; logDate: string; minutes: number; subjects: string; notes: string | null }[] }

export function AppHome() {
  const qc = useQueryClient();
  const signedIn = !!tokens.get("student");
  const me = useQuery({ queryKey: ["student-me"], queryFn: () => student.get<{ name: string; stage: string; croName: string | null }>("/api/v1/app/me"), enabled: signedIn });
  const logs = useQuery({ queryKey: ["logs"], queryFn: () => student.get<LogsDto>("/api/v1/app/daily-logs"), enabled: signedIn, refetchInterval: 5000 });
  const [minutes, setMinutes] = useState("60");
  const [subjects, setSubjects] = useState("Maths");
  const save = useMutation({
    mutationFn: () => student.post("/api/v1/app/daily-logs", { minutes: Number(minutes), subjects }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["logs"] }),
  });

  if (!signedIn) return <Navigate to="/app/login" replace />;
  if (me.data && me.data.stage !== "Active") return <Navigate to="/app/onboarding" replace />;
  const loggedToday = logs.data?.items.some((l) => l.logDate === logs.data!.today);

  return (
    <Phone>
      <h2>Hi {me.data?.name.split(" ")[0]} 👋</h2>
      <div className="content-card">
        <strong>Today's study log</strong>
        {loggedToday ? (
          <div className="alert good" style={{ marginTop: 8 }}>Logged for today. Nice!</div>
        ) : (
          <div className="stack" style={{ marginTop: 8 }}>
            <label>Minutes studied<input type="number" value={minutes} onChange={(e) => setMinutes(e.target.value)} /></label>
            <label>Subjects<input value={subjects} onChange={(e) => setSubjects(e.target.value)} /></label>
            <button disabled={save.isPending} onClick={() => save.mutate()}>Save today's log</button>
            <ErrorBox error={save.error} />
          </div>
        )}
      </div>
      <div>
        <h3>Recent logs</h3>
        {logs.data?.items.length ? logs.data.items.map((l) => (
          <div key={l.id} className="row between small" style={{ padding: "4px 0", borderBottom: "1px dashed var(--line)" }}>
            <span>{l.logDate}</span><span>{l.minutes} min · {l.subjects}</span>
          </div>
        )) : <div className="muted small">No logs yet.</div>}
      </div>
      <p className="muted small">Your counsellor: {me.data?.croName ?? "—"}</p>
    </Phone>
  );
}

function deviceId() {
  let id = localStorage.getItem("alcovia.deviceId");
  if (!id) {
    id = crypto.randomUUID();
    localStorage.setItem("alcovia.deviceId", id);
  }
  return id;
}
