import { useState } from "react";
import { useNavigate } from "react-router-dom";
import { api, tokens } from "../api/client";
import { ErrorBox } from "../components/ui";

export default function Login() {
  const navigate = useNavigate();
  const [email, setEmail] = useState("admin@alcovia.test");
  const [password, setPassword] = useState("admin123");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const r = await api<{ token: string }>("/api/v1/auth/login", { body: { email, password } });
      tokens.set("staff", r.token);
      navigate("/admin/pipeline");
    } catch (err) {
      setError(err);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="public">
      <form className="panel card stack" onSubmit={submit}>
        <div className="logo">Alcovia · Admin</div>
        <h1>Sign in</h1>
        <ErrorBox error={error} />
        <label>
          Email
          <input value={email} onChange={(e) => setEmail(e.target.value)} autoComplete="username" />
        </label>
        <label>
          Password
          <input type="password" value={password} onChange={(e) => setPassword(e.target.value)} autoComplete="current-password" />
        </label>
        <button disabled={busy}>{busy ? "Signing in…" : "Sign in"}</button>
        <p className="muted small">
          Demo accounts: admin@alcovia.test / admin123 (admin), priya.cro@alcovia.test / cro123 (CRO).
        </p>
      </form>
    </div>
  );
}
