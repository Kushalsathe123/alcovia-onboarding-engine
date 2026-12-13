// All times come from the API in UTC and are shown in IST, whatever the viewer's time zone.

const IST = "Asia/Kolkata";

const dateTime = new Intl.DateTimeFormat("en-IN", {
  timeZone: IST,
  day: "2-digit",
  month: "short",
  hour: "2-digit",
  minute: "2-digit",
  hour12: false,
});

const timeOnly = new Intl.DateTimeFormat("en-IN", { timeZone: IST, hour: "2-digit", minute: "2-digit", hour12: false });

export function ist(utc: string | null | undefined): string {
  if (!utc) return "—";
  return `${dateTime.format(new Date(utc))} IST`;
}

export function istTime(utc: string): string {
  return timeOnly.format(new Date(utc));
}

/** "3 h 20 m", "2 d 4 h" */
export function duration(hours: number): string {
  if (hours < 1) return `${Math.max(0, Math.round(hours * 60))} m`;
  if (hours < 48) {
    const h = Math.floor(hours);
    const m = Math.round((hours - h) * 60);
    return m ? `${h} h ${m} m` : `${h} h`;
  }
  const d = Math.floor(hours / 24);
  const h = Math.round(hours - d * 24);
  return h ? `${d} d ${h} h` : `${d} d`;
}

/** Relative to the server's (possibly simulated) now. */
export function fromNow(utc: string | null, serverNow: string): string {
  if (!utc) return "—";
  const diffH = (new Date(utc).getTime() - new Date(serverNow).getTime()) / 3_600_000;
  return diffH >= 0 ? `in ${duration(diffH)}` : `${duration(-diffH)} ago`;
}

export const humanize = (s: string) => s.replace(/_/g, " ").replace(/([a-z])([A-Z])/g, "$1 $2");
