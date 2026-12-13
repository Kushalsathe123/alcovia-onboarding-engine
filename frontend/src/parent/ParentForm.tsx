import { useEffect, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { useNavigate, useParams } from "react-router-dom";
import { api, ApiError } from "../api/client";
import { ErrorBox, Loading } from "../components/ui";

interface FormInfo { studentFirstName: string; parentName: string; expiresAt: string }

export default function ParentForm() {
  const { token = "" } = useParams();
  const navigate = useNavigate();
  const info = useQuery({ queryKey: ["parent-form", token], queryFn: () => api<FormInfo>(`/api/v1/parent-forms/${token}`), retry: false });
  const [form, setForm] = useState({ parentName: "", parentEmail: "", studentName: "", studentDob: "", studentPhone: "", school: "", grade: "", city: "", consent: false });
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (info.data) setForm((f) => (f.parentName ? f : { ...f, parentName: info.data.parentName }));
  }, [info.data]);

  if (info.isLoading) return <div className="public"><Loading /></div>;
  if (info.error) {
    const e = info.error as ApiError;
    return <Shell><h1>{e.title}</h1><p className="muted">{e.detail ?? "This link can't be used."}</p></Shell>;
  }

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await api(`/api/v1/parent-forms/${token}`, {
        body: { ...form, studentDob: form.studentDob || null, studentPhone: form.studentPhone || null },
      });
      navigate(`/onboard/${token}/done`, { replace: true });
    } catch (err) {
      setError(err);
    } finally {
      setBusy(false);
    }
  }

  const set = (k: keyof typeof form) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => setForm({ ...form, [k]: e.target.value });

  return (
    <Shell>
      <h1>Welcome to Alcovia</h1>
      <p className="muted">Hi {info.data?.parentName}, this takes about 3 minutes. It helps us set up {info.data?.studentFirstName}'s programme.</p>
      <form className="stack" onSubmit={submit}>
        <ErrorBox error={error} />
        <h3>About you</h3>
        <label>Your name<input value={form.parentName} onChange={set("parentName")} required /></label>
        <label>Your email<input type="email" value={form.parentEmail} onChange={set("parentEmail")} required /></label>
        <h3>About your child</h3>
        <label>Full name<input value={form.studentName} onChange={set("studentName")} placeholder={info.data?.studentFirstName} required /></label>
        <div className="form-grid">
          <label>Date of birth<input type="date" value={form.studentDob} onChange={set("studentDob")} /></label>
          <label>Grade
            <select value={form.grade} onChange={set("grade")} required>
              <option value="">Select</option>
              {["8", "9", "10", "11", "12"].map((g) => <option key={g}>{g}</option>)}
            </select>
          </label>
        </div>
        <label>School<input value={form.school} onChange={set("school")} required /></label>
        <label>City<input value={form.city} onChange={set("city")} /></label>
        <label>Your child's mobile (optional)
          <input value={form.studentPhone} onChange={set("studentPhone")} placeholder="We'll send the app link here too" />
        </label>
        <label className="inline">
          <input type="checkbox" checked={form.consent} onChange={(e) => setForm({ ...form, consent: e.target.checked })} />
          I agree to Alcovia contacting me and my child about the programme on WhatsApp, SMS and email.
        </label>
        <button disabled={busy || !form.consent}>{busy ? "Submitting…" : "Submit"}</button>
        <p className="muted small">This link is private to your family and expires on {info.data ? new Date(info.data.expiresAt).toLocaleDateString("en-IN", { day: "numeric", month: "short" }) : ""}.</p>
      </form>
    </Shell>
  );
}

export function ParentFormDone() {
  return (
    <Shell>
      <h1>Thank you!</h1>
      <p>We've sent the Alcovia app download link to your phone (and your child's, if you added it).</p>
      <p className="muted">Your counsellor will be in touch. You can close this page.</p>
    </Shell>
  );
}

export function ParentFormExpired() {
  return (
    <Shell>
      <h1>This link has expired</h1>
      <p className="muted">Your counsellor will send you a new one. You can also reply to our message to ask for it.</p>
    </Shell>
  );
}

function Shell({ children }: { children: React.ReactNode }) {
  return (
    <div className="public">
      <div className="panel card stack">
        <div className="logo">Alcovia</div>
        {children}
      </div>
    </div>
  );
}
