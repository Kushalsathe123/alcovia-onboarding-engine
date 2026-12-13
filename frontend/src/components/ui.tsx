import type { ReactNode } from "react";
import { ApiError } from "../api/client";
import type { NotificationStatus, Stage } from "../api/types";
import { STAGE_LABEL } from "../api/types";

export function ErrorBox({ error }: { error: unknown }) {
  if (!error) return null;
  const msg = error instanceof ApiError ? (error.detail ? `${error.title}. ${error.detail}` : error.title) : String(error);
  return <div className="alert bad">{msg}</div>;
}

export function Loading({ what = "Loading" }: { what?: string }) {
  return <div className="empty">{what}…</div>;
}

export function Empty({ children }: { children: ReactNode }) {
  return <div className="empty">{children}</div>;
}

const STATUS_TONE: Record<NotificationStatus, string> = {
  Queued: "info",
  Sending: "info",
  Sent: "accent",
  Delivered: "good",
  Failed: "warn",
  Dead: "bad",
  Cancelled: "",
};

export function StatusPill({ status }: { status: NotificationStatus | string }) {
  return <span className={`pill ${STATUS_TONE[status as NotificationStatus] ?? ""}`}>{status}</span>;
}

export function StagePill({ stage }: { stage: Stage }) {
  const tone = stage === "Active" ? "good" : stage === "InAppOnboarding" ? "accent" : "info";
  return <span className={`pill ${tone}`}>{STAGE_LABEL[stage]}</span>;
}

export function Pill({ tone = "", children }: { tone?: string; children: ReactNode }) {
  return <span className={`pill ${tone}`}>{children}</span>;
}
