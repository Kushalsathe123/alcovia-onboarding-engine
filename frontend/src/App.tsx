import { Navigate, Route, Routes } from "react-router-dom";
import AdminLayout from "./admin/AdminLayout";
import Login from "./admin/Login";
import Pipeline from "./admin/Pipeline";
import StudentDetailPage from "./admin/StudentDetail";
import NeedsAttention from "./admin/NeedsAttention";
import Outbox from "./admin/Outbox";
import GrantTrial from "./admin/GrantTrial";
import SettingsPage from "./admin/Settings";
import Templates from "./admin/Templates";
import FlowEditor from "./admin/FlowEditor";
import DevTools from "./admin/DevTools";
import ParentForm, { ParentFormDone, ParentFormExpired } from "./parent/ParentForm";
import { AppDownload, AppHome, AppLogin, AppOnboarding } from "./student/StudentApp";

export default function App() {
  return (
    <Routes>
      <Route path="/" element={<Navigate to="/admin" replace />} />
      <Route path="/login" element={<Login />} />

      <Route path="/admin" element={<AdminLayout />}>
        <Route index element={<Navigate to="pipeline" replace />} />
        <Route path="pipeline" element={<Pipeline />} />
        <Route path="students/:id" element={<StudentDetailPage />} />
        <Route path="needs-attention" element={<NeedsAttention />} />
        <Route path="outbox" element={<Outbox />} />
        <Route path="trials/new" element={<GrantTrial />} />
        <Route path="settings" element={<SettingsPage />} />
        <Route path="templates" element={<Templates />} />
        <Route path="templates/:key" element={<Templates />} />
        <Route path="onboarding-flow" element={<FlowEditor />} />
        <Route path="dev" element={<DevTools />} />
      </Route>

      <Route path="/onboard/expired" element={<ParentFormExpired />} />
      <Route path="/onboard/:token" element={<ParentForm />} />
      <Route path="/onboard/:token/done" element={<ParentFormDone />} />

      <Route path="/app" element={<Navigate to="/app/login" replace />} />
      <Route path="/app/download/:token" element={<AppDownload />} />
      <Route path="/app/login" element={<AppLogin />} />
      <Route path="/app/onboarding" element={<AppOnboarding />} />
      <Route path="/app/home" element={<AppHome />} />

      <Route path="*" element={<Navigate to="/admin" replace />} />
    </Routes>
  );
}
