import { useEffect, useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate, useParams } from "react-router-dom";
import { staff } from "../api/client";
import type { MessageTemplate } from "../api/types";
import { ErrorBox, Loading } from "../components/ui";

export default function Templates() {
  const { key } = useParams();
  const navigate = useNavigate();
  const list = useQuery({ queryKey: ["templates"], queryFn: () => staff.get<MessageTemplate[]>("/api/v1/admin/templates") });

  useEffect(() => {
    if (!key && list.data?.length) navigate(`/admin/templates/${list.data[0].key}`, { replace: true });
  }, [key, list.data, navigate]);

  return (
    <div className="stack">
      <div>
        <h1>Message templates</h1>
        <div className="muted">Copy for every automated message. Use {"{{placeholders}}"}; the preview shows the result.</div>
      </div>
      <div className="grid" style={{ gridTemplateColumns: "280px 1fr" }}>
        <div className="card" style={{ padding: 8 }}>
          {list.data?.map((t) => (
            <Link key={t.key} to={`/admin/templates/${t.key}`} className="scard" style={{ borderColor: t.key === key ? "var(--accent)" : undefined }}>
              <code>{t.key}</code>
              <div className="muted small">{t.description}</div>
            </Link>
          ))}
        </div>
        {key && list.data ? <Editor key={key} template={list.data.find((t) => t.key === key)} /> : <Loading />}
      </div>
    </div>
  );
}

function Editor({ template }: { template?: MessageTemplate }) {
  const qc = useQueryClient();
  const [subject, setSubject] = useState(template?.subject ?? "");
  const [body, setBody] = useState(template?.body ?? "");
  const [error, setError] = useState<unknown>(null);
  const [saved, setSaved] = useState(false);

  const preview = useQuery({
    queryKey: ["template-preview", template?.key, subject, body],
    queryFn: () => staff.post<{ subject: string | null; body: string; available: string[] }>(`/api/v1/admin/templates/${template!.key}/preview`, { subject: subject || null, body }),
    enabled: !!template,
  });

  if (!template) return <div className="card">Template not found.</div>;

  async function save() {
    setError(null);
    try {
      await staff.put(`/api/v1/admin/templates/${template!.key}`, { version: template!.version, subject, body });
      setSaved(true);
      qc.invalidateQueries({ queryKey: ["templates"] });
    } catch (e) {
      setError(e);
    }
  }

  return (
    <div className="card stack">
      <div className="row between">
        <h2><code>{template.key}</code></h2>
        <button onClick={save}>Save</button>
      </div>
      <div className="muted small">{template.description} · version {template.version}</div>
      <ErrorBox error={error} />
      {saved && <div className="alert good">Saved. New messages use this copy.</div>}
      <label>Email subject (empty for SMS/WhatsApp-only)<input value={subject} onChange={(e) => { setSaved(false); setSubject(e.target.value); }} /></label>
      <label>Body<textarea value={body} onChange={(e) => { setSaved(false); setBody(e.target.value); }} rows={6} /></label>
      <div>
        <h3>Preview</h3>
        <div className="content-card">
          {preview.data?.subject && <div><strong>{preview.data.subject}</strong></div>}
          <div style={{ whiteSpace: "pre-wrap" }}>{preview.data?.body}</div>
        </div>
        <div className="muted small" style={{ marginTop: 6 }}>
          Available: {preview.data?.available.map((a) => <code key={a} style={{ marginRight: 6 }}>{`{{${a}}}`}</code>)}
        </div>
      </div>
    </div>
  );
}
