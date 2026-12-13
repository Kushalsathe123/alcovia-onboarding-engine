// Small typed fetch wrapper. Errors from the API are RFC 7807 problem details.

const BASE = (import.meta.env.VITE_API_URL as string | undefined)?.replace(/\/$/, "") ?? "";

export class ApiError extends Error {
  constructor(public status: number, public title: string, public detail?: string) {
    super(detail ? `${title}: ${detail}` : title);
  }
}

export type Audience = "staff" | "student";

const TOKEN_KEYS: Record<Audience, string> = { staff: "alcovia.staffToken", student: "alcovia.studentToken" };

export const tokens = {
  get: (a: Audience) => localStorage.getItem(TOKEN_KEYS[a]),
  set: (a: Audience, t: string) => localStorage.setItem(TOKEN_KEYS[a], t),
  clear: (a: Audience) => localStorage.removeItem(TOKEN_KEYS[a]),
};

interface RequestOptions {
  method?: string;
  body?: unknown;
  auth?: Audience;
  headers?: Record<string, string>;
}

export async function api<T>(path: string, opts: RequestOptions = {}): Promise<T> {
  const headers: Record<string, string> = { Accept: "application/json", ...opts.headers };
  if (opts.body !== undefined) headers["Content-Type"] = "application/json";
  if (opts.auth) {
    const t = tokens.get(opts.auth);
    if (t) headers.Authorization = `Bearer ${t}`;
  }
  const res = await fetch(`${BASE}${path}`, {
    method: opts.method ?? (opts.body !== undefined ? "POST" : "GET"),
    headers,
    body: opts.body !== undefined ? JSON.stringify(opts.body) : undefined,
  });
  const text = await res.text();
  const data = text ? safeJson(text) : null;
  if (!res.ok) {
    if (res.status === 401 && opts.auth) tokens.clear(opts.auth);
    const p = (data ?? {}) as { title?: string; detail?: string };
    throw new ApiError(res.status, p.title ?? res.statusText ?? "Request failed", p.detail);
  }
  return data as T;
}

function safeJson(text: string): unknown {
  try {
    return JSON.parse(text);
  } catch {
    return { title: text };
  }
}

/** Staff calls: admin panel. */
export const staff = {
  get: <T,>(path: string) => api<T>(path, { auth: "staff" }),
  post: <T,>(path: string, body: unknown = {}, headers?: Record<string, string>) => api<T>(path, { auth: "staff", body, headers }),
  put: <T,>(path: string, body: unknown) => api<T>(path, { auth: "staff", method: "PUT", body }),
  patch: <T,>(path: string, body: unknown) => api<T>(path, { auth: "staff", method: "PATCH", body }),
};

/** Student app calls. */
export const student = {
  get: <T,>(path: string) => api<T>(path, { auth: "student" }),
  post: <T,>(path: string, body: unknown = {}) => api<T>(path, { auth: "student", body }),
};

export const newIdempotencyKey = () => crypto.randomUUID();
