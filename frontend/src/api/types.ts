export type Stage = "AwaitingParentForm" | "AwaitingAppLogin" | "InAppOnboarding" | "Active";
export type Channel = "WhatsApp" | "Sms" | "Email";
export type Recipient = "Parent" | "Student" | "Cro";
export type NotificationStatus = "Queued" | "Sending" | "Sent" | "Delivered" | "Failed" | "Dead" | "Cancelled";
export type ContactStatus = "Ok" | "Invalid" | "Bounced";

export const STAGES: Stage[] = ["AwaitingParentForm", "AwaitingAppLogin", "InAppOnboarding", "Active"];

export const STAGE_LABEL: Record<Stage, string> = {
  AwaitingParentForm: "Awaiting parent form",
  AwaitingAppLogin: "Awaiting app login",
  InAppOnboarding: "In-app onboarding",
  Active: "Active",
};

export interface StudentRow {
  id: string;
  name: string;
  stage: Stage;
  stageEnteredAt: string;
  hoursInStage: number;
  stuck: boolean;
  paused: boolean;
  escalated: boolean;
  escalationReason: string | null;
  source: "Razorpay" | "Trial";
  croName: string | null;
  parentName: string | null;
  parentPhone: string | null;
  phoneStatus: ContactStatus | null;
  emailStatus: ContactStatus | null;
  nextActionAt: string | null;
  nextAction: string | null;
  lastMessageAt: string | null;
  createdAt: string;
}

export interface Page<T> {
  items: T[];
  page: number;
  pageSize: number;
  total: number;
}

export interface PipelineSummary {
  serverNow: string;
  stuckAfterHours: number;
  total: number;
  stages: { stage: Stage; count: number; stuck: number; paused: number; escalated: number }[];
  deadMessages: number;
  queuedMessages: number;
}

export interface Attempt {
  attemptNo: number;
  at: string;
  outcome: string;
  errorCode: string | null;
  errorMessage: string | null;
}

export interface NotificationDto {
  id: string;
  studentId: string;
  studentName: string | null;
  recipient: Recipient;
  channel: Channel;
  toAddress: string;
  templateKey: string;
  subject: string | null;
  body: string;
  status: NotificationStatus;
  attempts: number;
  nextAttemptAt: string;
  lastError: string | null;
  providerMessageId: string | null;
  fallbackOfId: string | null;
  isOverride: boolean;
  createdAt: string;
  sentAt: string | null;
  deliveredAt: string | null;
  attemptLog: Attempt[] | null;
}

export interface JobDto {
  id: string;
  type: "ParentFormReminder" | "AppLoginReminder" | "Escalate";
  reminderNumber: number;
  stage: Stage;
  cycle: number;
  runAt: string;
  status: string;
  attempts: number;
  lastError: string | null;
}

export interface StudentDetail {
  id: string;
  name: string;
  phone: string | null;
  stage: Stage;
  stageEnteredAt: string;
  hoursInStage: number;
  source: string;
  paused: boolean;
  pauseReason: string | null;
  escalatedAt: string | null;
  escalationReason: string | null;
  reminderCycle: number;
  croId: string | null;
  croName: string | null;
  parent: { id: string; name: string; phone: string; email: string; phoneStatus: ContactStatus; emailStatus: ContactStatus } | null;
  school: string | null;
  grade: string | null;
  city: string | null;
  dateOfBirth: string | null;
  createdAt: string;
  formCompletedAt: string | null;
  firstLoginAt: string | null;
  activatedAt: string | null;
  upcomingJobs: JobDto[];
  remindersSentThisStage: number;
  appLink: { firstClickedAt: string | null; clickCount: number; expiresAt: string } | null;
}

export interface TimelineItem {
  at: string;
  kind: "stage" | "action" | "message";
  title: string;
  detail: string | null;
  status: string | null;
  notificationId: string | null;
}

export interface NeedsAttentionItem {
  type: string;
  studentId: string;
  studentName: string;
  stage: Stage;
  detail: string;
  at: string;
  suggestedFix: string;
  notificationId: string | null;
}

export interface EngineSettings {
  parentFormReminderIntervalHours: number;
  appLoginReminderIntervalHours: number;
  maxReminders: number;
  croCallAtReminder: number;
  timeZone: string;
  sendWindowStart: string;
  sendWindowEnd: string;
  deferredJitterMinutes: number;
  retryDelaysMinutes: number[];
  parentChannelOrder: Channel[];
  studentChannelOrder: Channel[];
  parentFormLinkDays: number;
  appLinkDays: number;
  stuckAfterHours: number;
  dailyLogRulesEnabled: boolean;
  dailyLogStudentNudgeAt: string;
  dailyLogParentNudgeAt: string;
  dailyLogEscalateAfterMissedDays: number;
  sessionRulesEnabled: boolean;
  sessionReminderHoursBefore: number;
  sessionMissedGraceMinutes: number;
}

export interface SessionDto {
  id: string;
  studentId: string;
  kind: "Class" | "Mentor";
  title: string;
  scheduledAt: string;
  status: "Scheduled" | "Attended" | "Missed";
}

export interface MessageTemplate {
  key: string;
  description: string;
  subject: string | null;
  body: string;
  version: number;
  updatedAt: string;
}

export interface FlowQuestion {
  key: string;
  text: string;
  type: "single" | "multi" | "text" | "number";
  options?: string[] | null;
  order: number;
  helpText?: string | null;
  showIf?: unknown;
}

export interface FlowContent {
  key: string;
  title: string;
  body: string;
  showIf?: unknown;
}

export interface FlowDefinition {
  questions: FlowQuestion[];
  content: FlowContent[];
}

export interface ClockInfo {
  realUtc: string;
  simulatedUtc: string;
  simulatedIst: string;
  offsetHours: number;
  inSendWindow: boolean;
  window: string;
}

export interface Cro {
  id: string;
  name: string;
  email: string;
  phone: string | null;
}
